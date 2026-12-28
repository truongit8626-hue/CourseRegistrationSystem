using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using CourseCapacity.Service.Protos;
using Grpc.Core;
using Registration.API.Contracts;
using Registration.API.Data;
using RegistrationEntity = Registration.API.Models.Registration;

namespace Registration.API.Services;

public class RegistrationWorkflowService : IRegistrationWorkflowService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly global::CourseCapacity.Service.Protos.CourseCapacity.CourseCapacityClient _courseCapacityClient;
    private readonly ILogger<RegistrationWorkflowService> _logger;

    public RegistrationWorkflowService(
        ApplicationDbContext dbContext,
        global::CourseCapacity.Service.Protos.CourseCapacity.CourseCapacityClient courseCapacityClient,
        ILogger<RegistrationWorkflowService> logger)
    {
        _dbContext = dbContext;
        _courseCapacityClient = courseCapacityClient;
        _logger = logger;
    }

    public async Task<RegistrationResponse> CreateAsync(
        CreateRegistrationRequest request,
        CancellationToken cancellationToken = default)
    {
        var studentExists = await _dbContext.Students
            .AnyAsync(student => student.Id == request.StudentId, cancellationToken);

        if (!studentExists)
        {
            throw new StudentNotFoundException(request.StudentId);
        }

        var existingRegistrations = await _dbContext.Registrations
            .Where(registration =>
                    registration.StudentId == request.StudentId
                    && registration.CourseSectionId == request.CourseSectionId
                    && (registration.Status == RegistrationEntity.Pending
                        || registration.Status == RegistrationEntity.Active
                        || registration.Status == RegistrationEntity.Cancelling))
            .Take(2)
            .ToListAsync(cancellationToken);

        if (existingRegistrations.Count > 1)
        {
            _logger.LogError(
                "Found multiple non-terminal registrations for student {StudentId} and course section {CourseSectionId}; refusing to continue.",
                request.StudentId,
                request.CourseSectionId);
            throw new MultipleNonTerminalRegistrationsException(
                request.StudentId,
                request.CourseSectionId);
        }

        var existingRegistration = existingRegistrations.SingleOrDefault();
        if (existingRegistration?.Status == RegistrationEntity.Active)
        {
            return ToResponse(existingRegistration);
        }

        if (existingRegistration?.Status == RegistrationEntity.Cancelling)
        {
            throw new DuplicateRegistrationException(
                request.StudentId,
                request.CourseSectionId);
        }

        RegistrationEntity registration;
        if (existingRegistration is not null)
        {
            registration = existingRegistration;
            if (registration.ReservationId is null || registration.ReservationId == Guid.Empty)
            {
                throw new CapacityServiceUnavailableException(
                    "The pending registration is missing a valid reservation ID.");
            }
        }
        else
        {
            CheckAvailabilityResponse availability;
            try
            {
                availability = await _courseCapacityClient.CheckAvailabilityAsync(
                    new CheckAvailabilityRequest { CourseSectionId = request.CourseSectionId },
                    deadline: DateTime.UtcNow.AddSeconds(5),
                    cancellationToken: cancellationToken);
            }
            catch (RpcException exception) when (IsUncertainCapacityFailure(exception))
            {
                throw CreateCapacityServiceUnavailableException(exception, cancellationToken);
            }

            if (!availability.Exists)
            {
                throw new CourseSectionNotFoundException(request.CourseSectionId);
            }

            if (availability.AvailableSeats <= 0)
            {
                throw new CourseSectionFullException(request.CourseSectionId);
            }

            registration = new RegistrationEntity
            {
                StudentId = request.StudentId,
                CourseSectionId = request.CourseSectionId,
                RegisteredAt = DateTime.UtcNow,
                Status = RegistrationEntity.Pending,
                ReservationId = Guid.NewGuid()
            };

            _dbContext.Registrations.Add(registration);
            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (IsNonTerminalRegistrationIndexViolation(exception))
            {
                throw new DuplicateRegistrationException(
                    request.StudentId,
                    request.CourseSectionId);
            }
        }

        return await ReservePendingRegistrationAsync(registration, cancellationToken);
    }

    public async Task RecoverPendingAsync(
        int registrationId,
        CancellationToken cancellationToken = default)
    {
        var registration = await _dbContext.Registrations
            .SingleOrDefaultAsync(item => item.Id == registrationId, cancellationToken);

        if (registration is null || registration.Status != RegistrationEntity.Pending)
        {
            return;
        }

        if (registration.ReservationId is null || registration.ReservationId == Guid.Empty)
        {
            throw new CapacityServiceUnavailableException(
                "The pending registration is missing a valid reservation ID.");
        }

        await ReservePendingRegistrationAsync(registration, cancellationToken);
    }

    private async Task<RegistrationResponse> ReservePendingRegistrationAsync(
        RegistrationEntity registration,
        CancellationToken cancellationToken)
    {
        var reservationIdForReserve = registration.ReservationId!.Value;
        ReserveSeatResponse reserveResponse;
        try
        {
            reserveResponse = await _courseCapacityClient.ReserveSeatAsync(
                new ReserveSeatRequest
                {
                    ReservationId = reservationIdForReserve.ToString(),
                    CourseSectionId = registration.CourseSectionId
                },
                deadline: DateTime.UtcNow.AddSeconds(5),
                cancellationToken: cancellationToken);
        }
        catch (RpcException exception) when (IsUncertainCapacityFailure(exception))
        {
            throw CreateCapacityServiceUnavailableException(exception, cancellationToken);
        }

        switch (reserveResponse.ResultCode)
        {
            case ReserveSeatResultCode.Success:
                var activated = await TryMarkPendingRegistrationActiveAsync(
                    registration,
                    cancellationToken);
                if (!activated)
                {
                    if (_dbContext.Entry(registration).State != EntityState.Detached
                        && registration.Status == RegistrationEntity.Active)
                    {
                        return ToResponse(registration);
                    }

                    await CompensateLostCreateRaceAsync(
                        registration,
                        reservationIdForReserve,
                        cancellationToken);
                    throw new DuplicateRegistrationException(
                        registration.StudentId,
                        registration.CourseSectionId);
                }
                break;

            case ReserveSeatResultCode.CourseSectionNotFound:
                await MarkCancelledAsync(registration, cancellationToken);
                throw new CourseSectionNotFoundException(registration.CourseSectionId);

            case ReserveSeatResultCode.CourseSectionFull:
                await MarkCancelledAsync(registration, cancellationToken);
                throw new CourseSectionFullException(registration.CourseSectionId);

            case ReserveSeatResultCode.InvalidReservation:
                await MarkCancelledAsync(registration, cancellationToken);
                throw new InvalidCapacityReservationException(registration.CourseSectionId);

            case ReserveSeatResultCode.ReservationAlreadyReleased:
                await MarkCancelledAsync(registration, cancellationToken);
                throw new ReservationAlreadyReleasedException(registration.CourseSectionId);

            case ReserveSeatResultCode.InternalError:
            default:
                throw new CapacityServiceUnavailableException(
                    "The course capacity service could not confirm the reservation result.");
        }

        return ToResponse(registration);
    }

    public async Task<RegistrationResponse> CancelAsync(
        int registrationId,
        CancellationToken cancellationToken = default)
    {
        var registration = await _dbContext.Registrations
            .SingleOrDefaultAsync(item => item.Id == registrationId, cancellationToken);

        if (registration is null)
        {
            throw new RegistrationNotFoundException(registrationId);
        }

        if (registration.Status == RegistrationEntity.Cancelled)
        {
            return ToResponse(registration);
        }
        if (registration.Status is not (RegistrationEntity.Active
            or RegistrationEntity.Pending
            or RegistrationEntity.Cancelling))
        {
            throw new InvalidRegistrationStateException(registration.Id, registration.Status);
        }

        if (registration.ReservationId is null || registration.ReservationId == Guid.Empty)
        {
            throw new InvalidCapacityReservationException(registration.CourseSectionId);
        }

        while (registration.Status is RegistrationEntity.Active or RegistrationEntity.Pending)
        {
            registration.Status = RegistrationEntity.Cancelling;
            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                await _dbContext.Entry(registration).ReloadAsync(cancellationToken);
                if (registration.Status == RegistrationEntity.Cancelled)
                {
                    return ToResponse(registration);
                }
            }
        }

        if (registration.Status == RegistrationEntity.Cancelled)
        {
            return ToResponse(registration);
        }
        if (registration.Status != RegistrationEntity.Cancelling)
        {
            throw new InvalidRegistrationStateException(registration.Id, registration.Status);
        }

        ReleaseSeatResponse releaseResponse;
        try
        {
            releaseResponse = await _courseCapacityClient.ReleaseSeatAsync(
                new ReleaseSeatRequest
                {
                    ReservationId = registration.ReservationId.Value.ToString(),
                    CourseSectionId = registration.CourseSectionId
                },
                deadline: DateTime.UtcNow.AddSeconds(5),
                cancellationToken: cancellationToken);
        }
        catch (RpcException exception) when (IsUncertainCapacityFailure(exception))
        {
            throw CreateCapacityServiceUnavailableException(exception, cancellationToken);
        }

        switch (releaseResponse.ResultCode)
        {
            case ReleaseSeatResultCode.Success:
            case ReleaseSeatResultCode.ReservationAlreadyReleased:
                registration.Status = RegistrationEntity.Cancelled;
                try
                {
                    await _dbContext.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    var entry = _dbContext.Entry(registration);
                    await entry.ReloadAsync(cancellationToken);
                    if (entry.State != EntityState.Detached
                        && registration.Status == RegistrationEntity.Cancelled)
                    {
                        return ToResponse(registration);
                    }

                    throw;
                }
                catch
                {
                    // Keep the tracked entity retryable if persistence failed. Capacity release is idempotent.
                    registration.Status = RegistrationEntity.Cancelling;
                    throw;
                }

                return ToResponse(registration);

            case ReleaseSeatResultCode.ReservationNotFound:
                throw new CapacityReservationNotFoundException(registration.ReservationId.Value);

            case ReleaseSeatResultCode.CourseSectionMismatch:
            case ReleaseSeatResultCode.InvalidReservation:
                throw new InvalidCapacityReservationException(registration.CourseSectionId);

            case ReleaseSeatResultCode.Unspecified:
            case ReleaseSeatResultCode.InternalError:
            default:
                throw new CapacityServiceUnavailableException(
                    "The course capacity service could not confirm the release result.");
        }
    }

    private static RegistrationResponse ToResponse(RegistrationEntity registration) =>
        new()
        {
            Id = registration.Id,
            StudentId = registration.StudentId,
            CourseSectionId = registration.CourseSectionId,
            Status = registration.Status,
            RegisteredAt = registration.RegisteredAt
        };

    private async Task<bool> TryMarkPendingRegistrationActiveAsync(
        RegistrationEntity registration,
        CancellationToken cancellationToken)
    {
        registration.Status = RegistrationEntity.Active;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await _dbContext.Entry(registration).ReloadAsync(cancellationToken);
            return false;
        }
    }

    private async Task CompensateLostCreateRaceAsync(
        RegistrationEntity registration,
        Guid reservationId,
        CancellationToken cancellationToken)
    {
        if (reservationId == Guid.Empty)
        {
            _logger.LogError(
                "Cannot compensate registration {RegistrationId} after losing the create/cancel race because its reservation ID is invalid.",
                registration.Id);
            return;
        }

        try
        {
            var releaseResponse = await _courseCapacityClient.ReleaseSeatAsync(
                new ReleaseSeatRequest
                {
                    ReservationId = reservationId.ToString(),
                    CourseSectionId = registration.CourseSectionId
                },
                deadline: DateTime.UtcNow.AddSeconds(5),
                cancellationToken: cancellationToken);

            if (releaseResponse.ResultCode is not (ReleaseSeatResultCode.Success
                or ReleaseSeatResultCode.ReservationAlreadyReleased))
            {
                _logger.LogError(
                    "Compensating release for registration {RegistrationId} returned {ReleaseResultCode}; registration status remains {RegistrationStatus}.",
                    registration.Id,
                    releaseResponse.ResultCode,
                    registration.Status);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Compensating release failed for registration {RegistrationId}; registration status remains {RegistrationStatus}.",
                registration.Id,
                registration.Status);

            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }
    }

    private async Task MarkCancelledAsync(
        RegistrationEntity registration,
        CancellationToken cancellationToken)
    {
        registration.Status = RegistrationEntity.Cancelled;
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private static bool IsNonTerminalRegistrationIndexViolation(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: 2601 or 2627 } sqlException
        && sqlException.Message.Contains(
            "UX_Registrations_NonTerminal_Student_CourseSection",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsUncertainCapacityFailure(RpcException exception) =>
        exception.StatusCode is StatusCode.DeadlineExceeded
            or StatusCode.Unavailable
            or StatusCode.Internal
            or StatusCode.Cancelled;

    private static Exception CreateCapacityServiceUnavailableException(
        RpcException exception,
        CancellationToken cancellationToken) =>
        exception.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested
            ? new OperationCanceledException(exception.Message, exception, cancellationToken)
            : new CapacityServiceUnavailableException(exception);
}
