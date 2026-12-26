using CourseCapacity.Service.Data;
using CourseCapacity.Service.Models;
using CourseCapacity.Service.Protos;
using Grpc.Core;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace CourseCapacity.Service.Services;

public class CourseCapacityGrpcService(
    ApplicationDbContext dbContext,
    ILogger<CourseCapacityGrpcService> logger)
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
                if (!await TryRollbackAsync(
                    transaction,
                    exception,
                    "Duplicate-key handling in ReserveSeat"))
                {
                    return new ReserveSeatResponse
                    {
                        Success = false,
                        Message = "Unable to reserve a seat.",
                        ResultCode = ReserveSeatResultCode.InternalError
                    };
                }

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
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            if (!await TryRollbackAsync(
                transaction,
                exception,
                "Cancellation while reserving a seat"))
            {
                return new ReserveSeatResponse
                {
                    Success = false,
                    Message = "Unable to reserve a seat.",
                    ResultCode = ReserveSeatResultCode.InternalError
                };
            }

            throw;
        }
        catch (Exception exception)
        {
            if (!await TryRollbackAsync(
                transaction,
                exception,
                "ReserveSeat operation failure"))
            {
                return new ReserveSeatResponse
                {
                    Success = false,
                    Message = "Unable to reserve a seat.",
                    ResultCode = ReserveSeatResultCode.InternalError
                };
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
            return new ReleaseSeatResponse
            {
                Success = false,
                Message = "Course section ID must be greater than zero.",
                ResultCode = ReleaseSeatResultCode.InvalidReservation
            };
        }

        if (!Guid.TryParse(request.ReservationId, out var reservationId) || reservationId == Guid.Empty)
        {
            return new ReleaseSeatResponse
            {
                Success = false,
                Message = "Reservation ID must be a non-empty GUID.",
                ResultCode = ReleaseSeatResultCode.InvalidReservation
            };
        }

        var cancellationToken = context.CancellationToken;
        for (var attempt = 0; attempt < 2; attempt++)
        {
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
                return new ReleaseSeatResponse
                {
                    Success = false,
                    Message = "Unable to release the seat.",
                    ResultCode = ReleaseSeatResultCode.InternalError
                };
            }

            await using (transaction)
            {
                CapacityReservation? tombstone = null;
                try
                {
                    var reservation = await FindReservationAsync(reservationId, cancellationToken);
                    if (reservation is null)
                    {
                        var courseSectionExists = await dbContext.CourseSections
                            .AnyAsync(section => section.Id == request.CourseSectionId, cancellationToken);
                        if (!courseSectionExists)
                        {
                            var missingResponse = await BuildReleaseResponseAsync(
                                null,
                                request.CourseSectionId,
                                cancellationToken);
                            await transaction.CommitAsync(cancellationToken);
                            return missingResponse;
                        }

                        var releasedAt = DateTime.UtcNow;
                        tombstone = new CapacityReservation
                        {
                            ReservationId = reservationId,
                            CourseSectionId = request.CourseSectionId,
                            Status = 2,
                            CreatedAt = releasedAt,
                            ReleasedAt = releasedAt
                        };
                        dbContext.CapacityReservations.Add(tombstone);
                        await dbContext.SaveChangesAsync(cancellationToken);
                        await transaction.CommitAsync(cancellationToken);

                        return await BuildReleaseResponseAsync(
                            tombstone,
                            request.CourseSectionId,
                            cancellationToken);
                    }

                    if (reservation.CourseSectionId != request.CourseSectionId
                        || reservation.Status != 1)
                    {
                        var response = await BuildReleaseResponseAsync(
                            reservation,
                            request.CourseSectionId,
                            cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        return response;
                    }

                    var releasedReservations = await dbContext.CapacityReservations
                        .Where(item => item.ReservationId == reservationId
                            && item.CourseSectionId == request.CourseSectionId
                            && item.Status == 1)
                        .ExecuteUpdateAsync(
                            setters => setters
                                .SetProperty(item => item.Status, 2)
                                .SetProperty(item => item.ReleasedAt, DateTime.UtcNow),
                            cancellationToken);

                    if (releasedReservations == 0)
                    {
                        if (!await TryRollbackAsync(
                            transaction,
                            null,
                            "ReleaseSeat found no active reservation to update"))
                        {
                            return new ReleaseSeatResponse
                            {
                                Success = false,
                                Message = "Unable to release the seat.",
                                ResultCode = ReleaseSeatResultCode.InternalError
                            };
                        }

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
                        if (!await TryRollbackAsync(
                            transaction,
                            null,
                            "ReleaseSeat could not decrement the course section count"))
                        {
                            return new ReleaseSeatResponse
                            {
                                Success = false,
                                Message = "Unable to release the seat.",
                                ResultCode = ReleaseSeatResultCode.InternalError
                            };
                        }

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
                        AvailableSeats = availability?.AvailableSeats ?? 0,
                        ResultCode = ReleaseSeatResultCode.Success
                    };
                }
                catch (DbUpdateException exception) when (IsUniqueConstraintViolation(exception))
                {
                    if (!await TryRollbackAsync(
                        transaction,
                        exception,
                        "Duplicate-key handling while creating a ReleaseSeat tombstone"))
                    {
                        return new ReleaseSeatResponse
                        {
                            Success = false,
                            Message = "Unable to release the seat.",
                            ResultCode = ReleaseSeatResultCode.InternalError
                        };
                    }

                    if (tombstone is not null)
                    {
                        dbContext.Entry(tombstone).State = EntityState.Detached;
                    }

                    if (attempt == 0)
                    {
                        continue;
                    }

                    return new ReleaseSeatResponse
                    {
                        Success = false,
                        Message = "Unable to release the seat.",
                        ResultCode = ReleaseSeatResultCode.InternalError
                    };
                }
                catch (OperationCanceledException exception)
                {
                    if (!await TryRollbackAsync(
                        transaction,
                        exception,
                        "Cancellation while releasing a seat"))
                    {
                        return new ReleaseSeatResponse
                        {
                            Success = false,
                            Message = "Unable to release the seat.",
                            ResultCode = ReleaseSeatResultCode.InternalError
                        };
                    }

                    throw;
                }
                catch (Exception exception)
                {
                    if (!await TryRollbackAsync(
                        transaction,
                        exception,
                        "ReleaseSeat operation failure"))
                    {
                        return new ReleaseSeatResponse
                        {
                            Success = false,
                            Message = "Unable to release the seat.",
                            ResultCode = ReleaseSeatResultCode.InternalError
                        };
                    }

                    return new ReleaseSeatResponse
                    {
                        Success = false,
                        Message = "Unable to release the seat.",
                        ResultCode = ReleaseSeatResultCode.InternalError
                    };
                }
            }
        }

        return new ReleaseSeatResponse
        {
            Success = false,
            Message = "Unable to release the seat.",
            ResultCode = ReleaseSeatResultCode.InternalError
        };
    }

    private async Task<bool> TryRollbackAsync(
        IDbContextTransaction transaction,
        Exception? originalException,
        string operation)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return true;
        }
        catch (Exception rollbackException)
        {
            if (originalException is not null)
            {
                logger.LogError(
                    originalException,
                    "{Operation} failed before rollback could be confirmed.",
                    operation);
            }

            logger.LogError(
                rollbackException,
                "Rollback failed during {Operation}; the DbContext will not be used further in this operation.",
                operation);
            return false;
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
                AvailableSeats = availableSeats,
                ResultCode = ReleaseSeatResultCode.ReservationNotFound
            };
        }

        if (reservation.CourseSectionId != requestedCourseSectionId)
        {
            return new ReleaseSeatResponse
            {
                Success = false,
                Message = "Reservation belongs to a different course section.",
                AvailableSeats = availableSeats,
                ResultCode = ReleaseSeatResultCode.CourseSectionMismatch
            };
        }

        if (reservation.Status == 2)
        {
            return new ReleaseSeatResponse
            {
                Success = true,
                Message = "Reservation was already released.",
                AvailableSeats = availableSeats,
                ResultCode = ReleaseSeatResultCode.ReservationAlreadyReleased
            };
        }

        return new ReleaseSeatResponse
        {
            Success = false,
            Message = "Reservation could not be released.",
            AvailableSeats = availableSeats,
            ResultCode = ReleaseSeatResultCode.InternalError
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
