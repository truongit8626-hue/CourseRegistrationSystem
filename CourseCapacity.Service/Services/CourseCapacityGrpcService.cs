using CourseCapacity.Service.Data;
using CourseCapacity.Service.Models;
using CourseCapacity.Service.Protos;
using Grpc.Core;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CourseCapacity.Service.Services;

public class CourseCapacityGrpcService(ApplicationDbContext dbContext)
    : global::CourseCapacity.Service.Protos.CourseCapacity.CourseCapacityBase
{
    public override async Task<CheckAvailabilityResponse> CheckAvailability(
        CheckAvailabilityRequest request,
        ServerCallContext context)
    {
        if (request.CourseSectionId <= 0)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Course section ID must be greater than zero."));
        }

        try
        {
            var courseSection = await dbContext.CourseSections
                .AsNoTracking()
                .Where(section => section.Id == request.CourseSectionId)
                .Select(section => new
                {
                    section.Capacity,
                    section.RegisteredCount
                })
                .SingleOrDefaultAsync(context.CancellationToken);

            if (courseSection is null)
            {
                return new CheckAvailabilityResponse { Exists = false };
            }

            return new CheckAvailabilityResponse
            {
                Exists = true,
                Capacity = courseSection.Capacity,
                RegisteredCount = courseSection.RegisteredCount,
                AvailableSeats = courseSection.Capacity - courseSection.RegisteredCount
            };
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new RpcException(new Status(
                StatusCode.Internal,
                "Unable to check course availability."));
        }
    }

    public override async Task<ReserveSeatResponse> ReserveSeat(
        ReserveSeatRequest request,
        ServerCallContext context)
    {
        if (request.CourseSectionId <= 0)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Course section ID must be greater than zero."));
        }

        if (!Guid.TryParse(request.ReservationId, out var reservationId) || reservationId == Guid.Empty)
        {
            return new ReserveSeatResponse
            {
                Success = false,
                Message = "Reservation ID must be a non-empty GUID.",
                ResultCode = ReserveSeatResultCode.InvalidReservation
            };
        }

        var cancellationToken = context.CancellationToken;
        IDbContextTransaction transaction;
        try
        {
            transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new ReserveSeatResponse
            {
                Success = false,
                Message = "Unable to reserve a seat.",
                ResultCode = ReserveSeatResultCode.InternalError
            };
        }

        await using var transactionScope = transaction;
        CapacityReservation? reservation = null;

        try
        {
            var existingReservation = await FindReservationAsync(reservationId, cancellationToken);
            if (existingReservation is not null)
            {
                var response = await BuildExistingReservationResponseAsync(
                    existingReservation,
                    request.CourseSectionId,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return response;
            }

            var updatedSections = await dbContext.CourseSections
                .Where(section => section.Id == request.CourseSectionId
                    && section.RegisteredCount < section.Capacity)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(
                        section => section.RegisteredCount,
                        section => section.RegisteredCount + 1),
                    cancellationToken);

            if (updatedSections == 0)
            {
                // A concurrent request with this same ID may have taken the final seat.
                existingReservation = await FindReservationAsync(reservationId, cancellationToken);
                if (existingReservation is not null)
                {
                    var response = await BuildExistingReservationResponseAsync(
                        existingReservation,
                        request.CourseSectionId,
                        cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return response;
                }

                var sectionAvailability = await FindAvailabilityAsync(
                    request.CourseSectionId,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                return sectionAvailability is null
                    ? new ReserveSeatResponse
                    {
                        Success = false,
                        Message = "Course section was not found.",
                        ResultCode = ReserveSeatResultCode.CourseSectionNotFound
                    }
                    : new ReserveSeatResponse
                    {
                        Success = false,
                        Message = "No seats are available.",
                        AvailableSeats = sectionAvailability.Value.AvailableSeats,
                        ResultCode = ReserveSeatResultCode.CourseSectionFull
                    };
            }

            reservation = new CapacityReservation
            {
                ReservationId = reservationId,
                CourseSectionId = request.CourseSectionId,
                Status = 1,
                CreatedAt = DateTime.UtcNow
            };

            dbContext.CapacityReservations.Add(reservation);
            await dbContext.SaveChangesAsync(cancellationToken);

            var availabilityAfterReservation = await FindAvailabilityAsync(
                request.CourseSectionId,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new ReserveSeatResponse
            {
                Success = true,
                Message = "Seat reserved successfully.",
                AvailableSeats = availabilityAfterReservation?.AvailableSeats ?? 0,
                ResultCode = ReserveSeatResultCode.Success
            };
        }
        catch (DbUpdateException exception) when (IsUniqueConstraintViolation(exception))
        {
            try
            {
                await transaction.RollbackAsync(cancellationToken);
                if (reservation is not null)
                {
                    dbContext.Entry(reservation).State = EntityState.Detached;
                }

                var existingReservation = await FindReservationAsync(reservationId, cancellationToken);
                if (existingReservation is null)
                {
                    return new ReserveSeatResponse
                    {
                        Success = false,
                        Message = "Unable to reserve a seat.",
                        ResultCode = ReserveSeatResultCode.InternalError
                    };
                }

                return await BuildExistingReservationResponseAsync(
                    existingReservation,
                    request.CourseSectionId,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return new ReserveSeatResponse
                {
                    Success = false,
                    Message = "Unable to reserve a seat.",
                    ResultCode = ReserveSeatResultCode.InternalError
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            try
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            catch (Exception)
            {
                // Preserve the generic gRPC error below without exposing database details.
            }

            return new ReserveSeatResponse
            {
                Success = false,
                Message = "Unable to reserve a seat.",
                ResultCode = ReserveSeatResultCode.InternalError
            };
        }
    }

    public override async Task<ReleaseSeatResponse> ReleaseSeat(
        ReleaseSeatRequest request,
        ServerCallContext context)
    {
        if (request.CourseSectionId <= 0)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Course section ID must be greater than zero."));
        }

        if (!Guid.TryParse(request.ReservationId, out var reservationId) || reservationId == Guid.Empty)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Reservation ID must be a non-empty GUID."));
        }

        var cancellationToken = context.CancellationToken;
        try
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

            try
            {
                var reservation = await FindReservationAsync(reservationId, cancellationToken);
                if (reservation is null
                    || reservation.CourseSectionId != request.CourseSectionId
                    || reservation.Status != 1)
                {
                    var response = await BuildReleaseResponseAsync(
                        reservation,
                        request.CourseSectionId,
                        cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return response;
                }

                var releasedAt = DateTime.UtcNow;
                var releasedReservations = await dbContext.CapacityReservations
                    .Where(item => item.ReservationId == reservationId
                        && item.CourseSectionId == request.CourseSectionId
                        && item.Status == 1)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(item => item.Status, 2)
                            .SetProperty(item => item.ReleasedAt, releasedAt),
                        cancellationToken);

                if (releasedReservations == 0)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    var currentReservation = await FindReservationAsync(reservationId, cancellationToken);
                    return await BuildReleaseResponseAsync(
                        currentReservation,
                        request.CourseSectionId,
                        cancellationToken);
                }

                var updatedSections = await dbContext.CourseSections
                    .Where(section => section.Id == request.CourseSectionId
                        && section.RegisteredCount > 0)
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(
                            section => section.RegisteredCount,
                            section => section.RegisteredCount - 1),
                        cancellationToken);

                if (updatedSections == 0)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    var currentReservation = await FindReservationAsync(reservationId, cancellationToken);
                    return await BuildReleaseResponseAsync(
                        currentReservation,
                        request.CourseSectionId,
                        cancellationToken);
                }

                var availability = await FindAvailabilityAsync(
                    request.CourseSectionId,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                return new ReleaseSeatResponse
                {
                    Success = true,
                    Message = "Seat released successfully.",
                    AvailableSeats = availability?.AvailableSeats ?? 0
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                try
                {
                    await transaction.RollbackAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Preserve the generic gRPC error below without exposing database details.
                }

                throw new RpcException(new Status(
                    StatusCode.Internal,
                    "Unable to release the seat."));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new RpcException(new Status(
                StatusCode.Internal,
                "Unable to release the seat."));
        }
    }

    private async Task<ReleaseSeatResponse> BuildReleaseResponseAsync(
        CapacityReservation? reservation,
        int requestedCourseSectionId,
        CancellationToken cancellationToken)
    {
        var availability = await FindAvailabilityAsync(
            requestedCourseSectionId,
            cancellationToken);
        var availableSeats = availability?.AvailableSeats ?? 0;

        if (reservation is null)
        {
            return new ReleaseSeatResponse
            {
                Success = false,
                Message = "Reservation was not found.",
                AvailableSeats = availableSeats
            };
        }

        if (reservation.CourseSectionId != requestedCourseSectionId)
        {
            return new ReleaseSeatResponse
            {
                Success = false,
                Message = "Reservation belongs to a different course section.",
                AvailableSeats = availableSeats
            };
        }

        if (reservation.Status == 2)
        {
            return new ReleaseSeatResponse
            {
                Success = true,
                Message = "Reservation was already released.",
                AvailableSeats = availableSeats
            };
        }

        return new ReleaseSeatResponse
        {
            Success = false,
            Message = "Reservation could not be released.",
            AvailableSeats = availableSeats
        };
    }

    private Task<CapacityReservation?> FindReservationAsync(
        Guid reservationId,
        CancellationToken cancellationToken) =>
        dbContext.CapacityReservations
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.ReservationId == reservationId,
                cancellationToken);

    private async Task<ReserveSeatResponse> BuildExistingReservationResponseAsync(
        CapacityReservation reservation,
        int requestedCourseSectionId,
        CancellationToken cancellationToken)
    {
        if (reservation.CourseSectionId != requestedCourseSectionId)
        {
            var requestedSectionAvailability = await FindAvailabilityAsync(
                requestedCourseSectionId,
                cancellationToken);

            return new ReserveSeatResponse
            {
                Success = false,
                Message = "Reservation ID is already associated with a different course section.",
                AvailableSeats = requestedSectionAvailability?.AvailableSeats ?? 0,
                ResultCode = ReserveSeatResultCode.InvalidReservation
            };
        }

        var availability = await FindAvailabilityAsync(
            reservation.CourseSectionId,
            cancellationToken);
        var availableSeats = availability?.AvailableSeats ?? 0;

        if (reservation.Status != 1)
        {
            return new ReserveSeatResponse
            {
                Success = false,
                Message = "Reservation ID cannot be reused after it has been released.",
                AvailableSeats = availableSeats,
                ResultCode = ReserveSeatResultCode.ReservationAlreadyReleased
            };
        }

        return new ReserveSeatResponse
        {
            Success = true,
            Message = "Seat is already reserved.",
            AvailableSeats = availableSeats,
            ResultCode = ReserveSeatResultCode.Success
        };
    }

    private async Task<(int Capacity, int RegisteredCount, int AvailableSeats)?> FindAvailabilityAsync(
        int courseSectionId,
        CancellationToken cancellationToken)
    {
        var section = await dbContext.CourseSections
            .AsNoTracking()
            .Where(item => item.Id == courseSectionId)
            .Select(item => new
            {
                item.Capacity,
                item.RegisteredCount
            })
            .SingleOrDefaultAsync(cancellationToken);

        return section is null
            ? null
            : (section.Capacity, section.RegisteredCount, section.Capacity - section.RegisteredCount);
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: 2601 or 2627 };
}
