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

        ReserveSeatResponse reserveResponse;
        try
        {
            reserveResponse = await _courseCapacityClient.ReserveSeatAsync(
                new ReserveSeatRequest
                {
                    ReservationId = registration.ReservationId!.Value.ToString(),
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
                registration.Status = RegistrationEntity.Active;
                await _dbContext.SaveChangesAsync(cancellationToken);
                break;

            case ReserveSeatResultCode.CourseSectionNotFound:
                await MarkCancelledAsync(registration, cancellationToken);
                throw new CourseSectionNotFoundException(request.CourseSectionId);

            case ReserveSeatResultCode.CourseSectionFull:
                await MarkCancelledAsync(registration, cancellationToken);
                throw new CourseSectionFullException(request.CourseSectionId);

            case ReserveSeatResultCode.InvalidReservation:
                await MarkCancelledAsync(registration, cancellationToken);
                throw new InvalidCapacityReservationException(request.CourseSectionId);

            case ReserveSeatResultCode.ReservationAlreadyReleased:
                await MarkCancelledAsync(registration, cancellationToken);
                throw new ReservationAlreadyReleasedException(request.CourseSectionId);

            case ReserveSeatResultCode.InternalError:
            default:
                throw new CapacityServiceUnavailableException(
                    "The course capacity service could not confirm the reservation result.");
        }

        return ToResponse(registration);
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
