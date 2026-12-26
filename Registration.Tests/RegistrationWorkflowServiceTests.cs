using CourseCapacity.Service.Protos;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Registration.API.Contracts;
using Registration.API.Data;
using Registration.API.Models;
using Registration.API.Services;
using RegistrationEntity = Registration.API.Models.Registration;
using CapacityClient = CourseCapacity.Service.Protos.CourseCapacity.CourseCapacityClient;

namespace Registration.Tests;

public class RegistrationWorkflowServiceTests
{
    [Fact]
    public async Task CreateAsync_WhenCancelWinsDuringDelayedReserve_DoesNotOverwriteCancelledAndCompensates()
    {
        var options = CreateDatabaseOptions(Guid.NewGuid().ToString());
        var (createDbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Pending,
            Guid.NewGuid(),
            options);
        await using (createDbContext)
        await using (var cancelDbContext = new ApplicationDbContext(options))
        {
            var reserveResponse = new TaskCompletionSource<ReserveSeatResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reserveCallStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var capacityClient = new FakeCourseCapacityClient
            {
                DelayedReserveResponse = reserveResponse,
                ReserveCallStarted = reserveCallStarted,
                TrackReservationState = true
            };
            var createTask = CreateService(createDbContext, capacityClient).CreateAsync(
                new CreateRegistrationRequest
                {
                    StudentId = registration.StudentId,
                    CourseSectionId = registration.CourseSectionId
                });

            await reserveCallStarted.Task;
            var cancellationResponse = await CreateService(cancelDbContext, capacityClient)
                .CancelAsync(registration.Id);

            Assert.Equal(RegistrationEntity.Cancelled, cancellationResponse.Status);
            Assert.False(capacityClient.ReservationIsActive);

            reserveResponse.SetResult(new ReserveSeatResponse
            {
                ResultCode = ReserveSeatResultCode.Success
            });

            await Assert.ThrowsAsync<DuplicateRegistrationException>(() => createTask);

            Assert.Equal(2, capacityClient.ReleaseSeatCallCount);
            Assert.Equal(registration.ReservationId!.Value.ToString(),
                capacityClient.ReceivedReleaseReservationId);
            Assert.False(capacityClient.ReservationIsActive);

            await using var verifyDbContext = new ApplicationDbContext(options);
            Assert.Equal(RegistrationEntity.Cancelled,
                (await verifyDbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Fact]
    public async Task CreateAsync_WhenCompensatingReleaseFails_LeavesCancellationStateAndDoesNotReturnActive()
    {
        var options = CreateDatabaseOptions(Guid.NewGuid().ToString());
        var (createDbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Pending,
            Guid.NewGuid(),
            options);
        await using (createDbContext)
        await using (var cancelDbContext = new ApplicationDbContext(options))
        {
            var reserveResponse = new TaskCompletionSource<ReserveSeatResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reserveCallStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var capacityClient = new FakeCourseCapacityClient(releaseRpcFailure: StatusCode.Unavailable)
            {
                DelayedReserveResponse = reserveResponse,
                ReserveCallStarted = reserveCallStarted,
                TrackReservationState = true
            };
            var createTask = CreateService(createDbContext, capacityClient).CreateAsync(
                new CreateRegistrationRequest
                {
                    StudentId = registration.StudentId,
                    CourseSectionId = registration.CourseSectionId
                });

            await reserveCallStarted.Task;
            await Assert.ThrowsAsync<CapacityServiceUnavailableException>(() =>
                CreateService(cancelDbContext, capacityClient).CancelAsync(registration.Id));
            Assert.Equal(RegistrationEntity.Cancelling,
                (await cancelDbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);

            reserveResponse.SetResult(new ReserveSeatResponse
            {
                ResultCode = ReserveSeatResultCode.Success
            });

            await Assert.ThrowsAsync<DuplicateRegistrationException>(() => createTask);

            Assert.Equal(2, capacityClient.ReleaseSeatCallCount);
            Assert.True(capacityClient.ReservationIsActive);
            await using var verifyDbContext = new ApplicationDbContext(options);
            Assert.Equal(RegistrationEntity.Cancelling,
                (await verifyDbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Fact]
    public async Task CreateAsync_WhenStatusChangesToUnexpectedValue_DoesNotOverwriteAndCompensates()
    {
        var options = CreateDatabaseOptions(Guid.NewGuid().ToString());
        var (createDbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Pending,
            Guid.NewGuid(),
            options);
        await using (createDbContext)
        await using (var competingDbContext = new ApplicationDbContext(options))
        {
            var reserveResponse = new TaskCompletionSource<ReserveSeatResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reserveCallStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var capacityClient = new FakeCourseCapacityClient
            {
                DelayedReserveResponse = reserveResponse,
                ReserveCallStarted = reserveCallStarted,
                TrackReservationState = true
            };
            var createTask = CreateService(createDbContext, capacityClient).CreateAsync(
                new CreateRegistrationRequest
                {
                    StudentId = registration.StudentId,
                    CourseSectionId = registration.CourseSectionId
                });
            await reserveCallStarted.Task;

            var competingRegistration = await competingDbContext.Registrations
                .SingleAsync(item => item.Id == registration.Id);
            competingRegistration.Status = 99;
            await competingDbContext.SaveChangesAsync();

            reserveResponse.SetResult(new ReserveSeatResponse
            {
                ResultCode = ReserveSeatResultCode.Success
            });

            await Assert.ThrowsAsync<DuplicateRegistrationException>(() => createTask);

            Assert.Equal(1, capacityClient.ReleaseSeatCallCount);
            Assert.False(capacityClient.ReservationIsActive);
            await using var verifyDbContext = new ApplicationDbContext(options);
            Assert.Equal(99,
                (await verifyDbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Theory]
    [InlineData(ReserveSeatResultCode.InternalError)]
    [InlineData(ReserveSeatResultCode.Unspecified)]
    [InlineData((ReserveSeatResultCode)99)]
    public async Task CreateAsync_WhenReserveResultIsUncertain_LeavesRegistrationPending(
        ReserveSeatResultCode resultCode)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();

        var student = new Student
        {
            StudentCode = $"S{Guid.NewGuid():N}"[..20],
            FullName = "Test Student",
            Email = "student@example.test",
            CreatedAt = DateTime.UtcNow
        };
        dbContext.Students.Add(student);
        await dbContext.SaveChangesAsync();

        var reservationId = Guid.NewGuid();
        var registration = new RegistrationEntity
        {
            StudentId = student.Id,
            CourseSectionId = 123,
            RegisteredAt = DateTime.UtcNow,
            Status = RegistrationEntity.Pending,
            ReservationId = reservationId
        };
        dbContext.Registrations.Add(registration);
        await dbContext.SaveChangesAsync();

        var capacityClient = new FakeCourseCapacityClient(resultCode);
        var service = new RegistrationWorkflowService(
            dbContext,
            capacityClient,
            NullLogger<RegistrationWorkflowService>.Instance);

        var exception = await Assert.ThrowsAsync<CapacityServiceUnavailableException>(() =>
            service.CreateAsync(new CreateRegistrationRequest
            {
                StudentId = student.Id,
                CourseSectionId = registration.CourseSectionId
            }));

        Assert.NotNull(exception);
        Assert.Equal(0, capacityClient.CheckAvailabilityCallCount);
        Assert.Equal(1, capacityClient.ReserveSeatCallCount);
        Assert.Equal(reservationId.ToString(), capacityClient.ReceivedReservationId);

        dbContext.ChangeTracker.Clear();
        var persistedRegistration = await dbContext.Registrations
            .SingleAsync(item => item.Id == registration.Id);
        Assert.Equal(RegistrationEntity.Pending, persistedRegistration.Status);
        Assert.Equal(reservationId, persistedRegistration.ReservationId);
    }

    [Fact]
    public async Task CreateAsync_WhenRegistrationIsAlreadyActive_ReturnsExistingRegistrationWithoutCallingGrpc()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();

        var student = new Student
        {
            StudentCode = $"S{Guid.NewGuid():N}"[..20],
            FullName = "Test Student",
            Email = "student@example.test",
            CreatedAt = DateTime.UtcNow
        };
        dbContext.Students.Add(student);
        await dbContext.SaveChangesAsync();

        var registeredAt = DateTime.UtcNow.AddMinutes(-5);
        var existingRegistration = new RegistrationEntity
        {
            StudentId = student.Id,
            CourseSectionId = 456,
            RegisteredAt = registeredAt,
            Status = RegistrationEntity.Active,
            ReservationId = Guid.NewGuid()
        };
        dbContext.Registrations.Add(existingRegistration);
        await dbContext.SaveChangesAsync();

        var capacityClient = new FakeCourseCapacityClient(ReserveSeatResultCode.InternalError);
        var service = new RegistrationWorkflowService(
            dbContext,
            capacityClient,
            NullLogger<RegistrationWorkflowService>.Instance);

        var response = await service.CreateAsync(new CreateRegistrationRequest
        {
            StudentId = student.Id,
            CourseSectionId = existingRegistration.CourseSectionId
        });

        Assert.Equal(existingRegistration.Id, response.Id);
        Assert.Equal(existingRegistration.StudentId, response.StudentId);
        Assert.Equal(existingRegistration.CourseSectionId, response.CourseSectionId);
        Assert.Equal(RegistrationEntity.Active, response.Status);
        Assert.Equal(registeredAt, response.RegisteredAt);
        Assert.Equal(0, capacityClient.CheckAvailabilityCallCount);
        Assert.Equal(0, capacityClient.ReserveSeatCallCount);
    }

    [Fact]
    public async Task CreateAsync_WhenRegistrationIsCancelling_ThrowsDuplicateWithoutCallingGrpc()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();

        var student = new Student
        {
            StudentCode = $"S{Guid.NewGuid():N}"[..20],
            FullName = "Test Student",
            Email = "student@example.test",
            CreatedAt = DateTime.UtcNow
        };
        dbContext.Students.Add(student);
        await dbContext.SaveChangesAsync();

        dbContext.Registrations.Add(new RegistrationEntity
        {
            StudentId = student.Id,
            CourseSectionId = 789,
            RegisteredAt = DateTime.UtcNow,
            Status = RegistrationEntity.Cancelling,
            ReservationId = Guid.NewGuid()
        });
        await dbContext.SaveChangesAsync();

        var capacityClient = new FakeCourseCapacityClient(ReserveSeatResultCode.Success);
        var service = new RegistrationWorkflowService(
            dbContext,
            capacityClient,
            NullLogger<RegistrationWorkflowService>.Instance);

        await Assert.ThrowsAsync<DuplicateRegistrationException>(() =>
            service.CreateAsync(new CreateRegistrationRequest
            {
                StudentId = student.Id,
                CourseSectionId = 789
            }));

        Assert.Equal(0, capacityClient.CheckAvailabilityCallCount);
        Assert.Equal(0, capacityClient.ReserveSeatCallCount);
    }

    [Fact]
    public async Task CreateAsync_WhenMultipleNonTerminalRegistrationsExist_ThrowsAndDoesNotCallGrpc()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();

        var student = new Student
        {
            StudentCode = $"S{Guid.NewGuid():N}"[..20],
            FullName = "Test Student",
            Email = "student@example.test",
            CreatedAt = DateTime.UtcNow
        };
        dbContext.Students.Add(student);
        await dbContext.SaveChangesAsync();

        dbContext.Registrations.AddRange(
            new RegistrationEntity
            {
                StudentId = student.Id,
                CourseSectionId = 987,
                RegisteredAt = DateTime.UtcNow,
                Status = RegistrationEntity.Pending,
                ReservationId = Guid.NewGuid()
            },
            new RegistrationEntity
            {
                StudentId = student.Id,
                CourseSectionId = 987,
                RegisteredAt = DateTime.UtcNow,
                Status = RegistrationEntity.Active,
                ReservationId = Guid.NewGuid()
            });
        await dbContext.SaveChangesAsync();

        var capacityClient = new FakeCourseCapacityClient(ReserveSeatResultCode.Success);
        var service = new RegistrationWorkflowService(
            dbContext,
            capacityClient,
            NullLogger<RegistrationWorkflowService>.Instance);

        await Assert.ThrowsAsync<MultipleNonTerminalRegistrationsException>(() =>
            service.CreateAsync(new CreateRegistrationRequest
            {
                StudentId = student.Id,
                CourseSectionId = 987
            }));

        Assert.Equal(0, capacityClient.CheckAvailabilityCallCount);
        Assert.Equal(0, capacityClient.ReserveSeatCallCount);
    }

    [Fact]
    public async Task CancelAsync_WhenActiveAndReleaseSucceeds_PersistsCancellingBeforeReleaseThenCancelled()
    {
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Active,
            Guid.NewGuid());
        await using (dbContext)
        {
            var capacityClient = new FakeCourseCapacityClient(
                releaseResultCode: ReleaseSeatResultCode.Success)
            {
                ReadRegistrationStatus = () => dbContext.Registrations
                    .Single(item => item.Id == registration.Id).Status
            };
            var service = CreateService(dbContext, capacityClient);
            using var cancellationSource = new CancellationTokenSource();

            var response = await service.CancelAsync(registration.Id, cancellationSource.Token);

            Assert.Equal(RegistrationEntity.Cancelling, capacityClient.RegistrationStatusAtReleaseCall);
            Assert.Equal(RegistrationEntity.Cancelled, response.Status);
            Assert.Equal(registration.ReservationId!.Value.ToString(), capacityClient.ReceivedReleaseReservationId);
            Assert.Equal(registration.CourseSectionId, capacityClient.ReceivedCourseSectionId);
            Assert.Equal(cancellationSource.Token, capacityClient.ReceivedCancellationToken);
            Assert.NotNull(capacityClient.ReceivedDeadline);
            Assert.InRange(
                capacityClient.ReceivedDeadline!.Value - DateTime.UtcNow,
                TimeSpan.FromSeconds(4),
                TimeSpan.FromSeconds(5));
            Assert.Equal(1, capacityClient.ReleaseSeatCallCount);
            Assert.Equal(RegistrationEntity.Cancelled,
                (await dbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Fact]
    public async Task CancelAsync_WhenTwoRequestsCancelConcurrently_BothSucceedAndReleaseCapacityOnce()
    {
        var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString());
        var saveBarrier = new CancelledRegistrationSaveBarrier(expectedArrivals: 2);
        optionsBuilder.AddInterceptors(saveBarrier);
        var options = optionsBuilder.Options;
        var (seedContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Active,
            Guid.NewGuid(),
            options);
        await seedContext.DisposeAsync();

        await using var firstDbContext = new ApplicationDbContext(options);
        await using var secondDbContext = new ApplicationDbContext(options);
        var releaseCoordinator = new ConcurrentReleaseCoordinator();
        var firstService = CreateService(
            firstDbContext,
            new FakeCourseCapacityClient(concurrentReleaseCoordinator: releaseCoordinator));
        var secondService = CreateService(
            secondDbContext,
            new FakeCourseCapacityClient(concurrentReleaseCoordinator: releaseCoordinator));

        var firstCancellation = firstService.CancelAsync(registration.Id);
        var secondCancellation = secondService.CancelAsync(registration.Id);
        var responses = await Task.WhenAll(firstCancellation, secondCancellation);

        Assert.All(responses, response => Assert.Equal(RegistrationEntity.Cancelled, response.Status));
        Assert.Equal(2, releaseCoordinator.ReleaseCallCount);
        Assert.Equal(1, releaseCoordinator.SuccessfulReleaseCount);
        await using var verificationContext = new ApplicationDbContext(options);
        Assert.Equal(RegistrationEntity.Cancelled,
            (await verificationContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
    }

    [Fact]
    public async Task CancelAsync_WhenCapacityAlreadyReleased_MarksRegistrationCancelled()
    {
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Cancelling,
            Guid.NewGuid());
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient(
                releaseResultCode: ReleaseSeatResultCode.ReservationAlreadyReleased);

            var response = await CreateService(dbContext, client).CancelAsync(registration.Id);

            Assert.Equal(RegistrationEntity.Cancelled, response.Status);
            Assert.Equal(1, client.ReleaseSeatCallCount);
        }
    }

    [Fact]
    public async Task CancelAsync_WhenCancellingRetriesWithSavedReservationId()
    {
        var reservationId = Guid.NewGuid();
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Cancelling,
            reservationId);
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient(
                releaseResultCode: ReleaseSeatResultCode.Success);

            await CreateService(dbContext, client).CancelAsync(registration.Id);

            Assert.Equal(reservationId.ToString(), client.ReceivedReleaseReservationId);
            Assert.Equal(1, client.ReleaseSeatCallCount);
        }
    }

    [Fact]
    public async Task CancelAsync_WhenPendingAndReleaseIsUncertain_PersistsCancellingForRetry()
    {
        var reservationId = Guid.NewGuid();
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Pending,
            reservationId);
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient(releaseRpcFailure: StatusCode.DeadlineExceeded);

            await Assert.ThrowsAsync<CapacityServiceUnavailableException>(() =>
                CreateService(dbContext, client).CancelAsync(registration.Id));

            Assert.Equal(reservationId.ToString(), client.ReceivedReleaseReservationId);
            Assert.Equal(RegistrationEntity.Cancelling,
                (await dbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Fact]
    public async Task CancelAsync_WhenAlreadyCancelled_ReturnsExistingResponseWithoutGrpc()
    {
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Cancelled,
            Guid.NewGuid());
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient();

            var response = await CreateService(dbContext, client).CancelAsync(registration.Id);

            Assert.Equal(registration.Id, response.Id);
            Assert.Equal(RegistrationEntity.Cancelled, response.Status);
            Assert.Equal(0, client.ReleaseSeatCallCount);
        }
    }

    [Theory]
    [InlineData(ReleaseSeatResultCode.ReservationNotFound, typeof(CapacityReservationNotFoundException))]
    [InlineData(ReleaseSeatResultCode.CourseSectionMismatch, typeof(InvalidCapacityReservationException))]
    [InlineData(ReleaseSeatResultCode.InvalidReservation, typeof(InvalidCapacityReservationException))]
    [InlineData(ReleaseSeatResultCode.Unspecified, typeof(CapacityServiceUnavailableException))]
    [InlineData(ReleaseSeatResultCode.InternalError, typeof(CapacityServiceUnavailableException))]
    public async Task CancelAsync_WhenReleaseResultIsNotSuccessful_LeavesRegistrationCancelling(
        ReleaseSeatResultCode resultCode,
        Type expectedExceptionType)
    {
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Cancelling,
            Guid.NewGuid());
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient(releaseResultCode: resultCode);

            var exception = await Record.ExceptionAsync(() =>
                CreateService(dbContext, client).CancelAsync(registration.Id));

            Assert.IsType(expectedExceptionType, exception);
            Assert.Equal(1, client.ReleaseSeatCallCount);
            Assert.Equal(RegistrationEntity.Cancelling,
                (await dbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Theory]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.Internal)]
    public async Task CancelAsync_WhenReleaseRpcIsUncertain_LeavesRegistrationCancelling(StatusCode statusCode)
    {
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Cancelling,
            Guid.NewGuid());
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient(releaseRpcFailure: statusCode);

            await Assert.ThrowsAsync<CapacityServiceUnavailableException>(() =>
                CreateService(dbContext, client).CancelAsync(registration.Id));

            Assert.Equal(RegistrationEntity.Cancelling,
                (await dbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Fact]
    public async Task CancelAsync_WhenRequestIsCancelled_PropagatesCancellationAndLeavesCancelling()
    {
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Cancelling,
            Guid.NewGuid());
        await using (dbContext)
        {
            using var cancellationSource = new CancellationTokenSource();
            var client = new FakeCourseCapacityClient(releaseRpcFailure: StatusCode.Cancelled)
            {
                OnReleaseCall = cancellationSource.Cancel
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CreateService(dbContext, client).CancelAsync(registration.Id, cancellationSource.Token));

            Assert.Equal(cancellationSource.Token, client.ReceivedCancellationToken);
            Assert.Equal(RegistrationEntity.Cancelling,
                (await dbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelAsync_WhenReservationIdIsMissingOrEmpty_DoesNotCallGrpc(bool isNull)
    {
        Guid? reservationId = isNull ? null : Guid.Empty;
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Active,
            reservationId);
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient();

            await Assert.ThrowsAsync<InvalidCapacityReservationException>(() =>
                CreateService(dbContext, client).CancelAsync(registration.Id));

            Assert.Equal(0, client.ReleaseSeatCallCount);
            Assert.Equal(RegistrationEntity.Active,
                (await dbContext.Registrations.SingleAsync(item => item.Id == registration.Id)).Status);
        }
    }

    [Fact]
    public async Task CancelAsync_WhenRegistrationDoesNotExist_ThrowsNotFound()
    {
        var (dbContext, _) = await CreatePersistedRegistrationAsync(
            RegistrationEntity.Active,
            Guid.NewGuid());
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient();

            await Assert.ThrowsAsync<RegistrationNotFoundException>(() =>
                CreateService(dbContext, client).CancelAsync(999999));

            Assert.Equal(0, client.ReleaseSeatCallCount);
        }
    }

    [Fact]
    public async Task CancelAsync_WhenStatusIsUnsupported_ThrowsWithoutCallingGrpc()
    {
        var (dbContext, registration) = await CreatePersistedRegistrationAsync(99, Guid.NewGuid());
        await using (dbContext)
        {
            var client = new FakeCourseCapacityClient();

            await Assert.ThrowsAsync<InvalidRegistrationStateException>(() =>
                CreateService(dbContext, client).CancelAsync(registration.Id));

            Assert.Equal(0, client.ReleaseSeatCallCount);
        }
    }

    private static RegistrationWorkflowService CreateService(
        ApplicationDbContext dbContext,
        FakeCourseCapacityClient capacityClient) =>
        new(dbContext, capacityClient, NullLogger<RegistrationWorkflowService>.Instance);

    private static DbContextOptions<ApplicationDbContext> CreateDatabaseOptions(string databaseName) =>
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;

    private static async Task<(ApplicationDbContext DbContext, RegistrationEntity Registration)>
        CreatePersistedRegistrationAsync(
            int status,
            Guid? reservationId,
            DbContextOptions<ApplicationDbContext>? options = null)
    {
        options ??= CreateDatabaseOptions(Guid.NewGuid().ToString());
        var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        var student = new Student
        {
            StudentCode = $"S{Guid.NewGuid():N}"[..20],
            FullName = "Test Student",
            Email = "student@example.test",
            CreatedAt = DateTime.UtcNow
        };
        dbContext.Students.Add(student);
        await dbContext.SaveChangesAsync();
        var registration = new RegistrationEntity
        {
            StudentId = student.Id,
            CourseSectionId = 321,
            RegisteredAt = DateTime.UtcNow,
            Status = status,
            ReservationId = reservationId
        };
        dbContext.Registrations.Add(registration);
        await dbContext.SaveChangesAsync();
        return (dbContext, registration);
    }

    private sealed class CancelledRegistrationSaveBarrier(int expectedArrivals) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _allArrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivalCount;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var isFinalCancellationSave = eventData.Context?.ChangeTracker
                .Entries<RegistrationEntity>()
                .Any(entry => entry.State == EntityState.Modified
                    && entry.Entity.Status == RegistrationEntity.Cancelled) == true;
            if (isFinalCancellationSave)
            {
                if (Interlocked.Increment(ref _arrivalCount) == expectedArrivals)
                {
                    _allArrived.TrySetResult();
                }

                await _allArrived.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class ConcurrentReleaseCoordinator
    {
        private readonly TaskCompletionSource _bothCallsArrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _releaseCallCount;
        private int _successfulReleaseCount;

        public int ReleaseCallCount => Volatile.Read(ref _releaseCallCount);

        public int SuccessfulReleaseCount => Volatile.Read(ref _successfulReleaseCount);

        public async Task<ReleaseSeatResultCode> ReleaseAsync()
        {
            if (Interlocked.Increment(ref _releaseCallCount) == 2)
            {
                _bothCallsArrived.TrySetResult();
            }

            await _bothCallsArrived.Task;
            return Interlocked.CompareExchange(ref _successfulReleaseCount, 1, 0) == 0
                ? ReleaseSeatResultCode.Success
                : ReleaseSeatResultCode.ReservationAlreadyReleased;
        }
    }

    private sealed class FakeCourseCapacityClient(
        ReserveSeatResultCode resultCode = ReserveSeatResultCode.InternalError,
        ReleaseSeatResultCode releaseResultCode = ReleaseSeatResultCode.Success,
        StatusCode? releaseRpcFailure = null,
        ConcurrentReleaseCoordinator? concurrentReleaseCoordinator = null) : CapacityClient
    {
        public int CheckAvailabilityCallCount { get; private set; }

        public int ReserveSeatCallCount { get; private set; }

        public string? ReceivedReservationId { get; private set; }

        public int ReleaseSeatCallCount { get; private set; }

        public string? ReceivedReleaseReservationId { get; private set; }

        public int ReceivedCourseSectionId { get; private set; }

        public CancellationToken ReceivedCancellationToken { get; private set; }

        public DateTime? ReceivedDeadline { get; private set; }

        public int? RegistrationStatusAtReleaseCall { get; private set; }

        public Func<int>? ReadRegistrationStatus { get; init; }

        public Action? OnReleaseCall { get; init; }

        public TaskCompletionSource<ReserveSeatResponse>? DelayedReserveResponse { get; init; }

        public TaskCompletionSource? ReserveCallStarted { get; init; }

        public bool TrackReservationState { get; init; }

        public bool ReservationIsActive { get; private set; }

        public override AsyncUnaryCall<CheckAvailabilityResponse> CheckAvailabilityAsync(
            CheckAvailabilityRequest request,
            CallOptions options)
        {
            CheckAvailabilityCallCount++;
            return CreateCall(new CheckAvailabilityResponse
            {
                Exists = true,
                AvailableSeats = 1
            });
        }

        public override AsyncUnaryCall<ReserveSeatResponse> ReserveSeatAsync(
            ReserveSeatRequest request,
            CallOptions options)
        {
            ReserveSeatCallCount++;
            ReceivedReservationId = request.ReservationId;
            if (TrackReservationState)
            {
                ReservationIsActive = true;
            }

            ReserveCallStarted?.TrySetResult();
            return DelayedReserveResponse is null
                ? CreateCall(new ReserveSeatResponse { ResultCode = resultCode })
                : CreateCall(DelayedReserveResponse.Task);
        }

        public override AsyncUnaryCall<ReleaseSeatResponse> ReleaseSeatAsync(
            ReleaseSeatRequest request,
            CallOptions options)
        {
            ReleaseSeatCallCount++;
            ReceivedReleaseReservationId = request.ReservationId;
            ReceivedCourseSectionId = request.CourseSectionId;
            ReceivedCancellationToken = options.CancellationToken;
            ReceivedDeadline = options.Deadline;
            RegistrationStatusAtReleaseCall = ReadRegistrationStatus?.Invoke();
            OnReleaseCall?.Invoke();

            if (concurrentReleaseCoordinator is not null)
            {
                return CreateCall(CreateConcurrentReleaseResponseAsync());
            }

            if (TrackReservationState && releaseRpcFailure is null)
            {
                var resultCode = ReservationIsActive
                    ? ReleaseSeatResultCode.Success
                    : ReleaseSeatResultCode.ReservationAlreadyReleased;
                ReservationIsActive = false;
                return CreateCall(new ReleaseSeatResponse { ResultCode = resultCode });
            }

            if (releaseRpcFailure is { } statusCode)
            {
                return CreateFailedCall<ReleaseSeatResponse>(
                    new RpcException(new Status(statusCode, "test RPC failure")));
            }

            return CreateCall(new ReleaseSeatResponse { ResultCode = releaseResultCode });
        }

        private async Task<ReleaseSeatResponse> CreateConcurrentReleaseResponseAsync() =>
            new() { ResultCode = await concurrentReleaseCoordinator!.ReleaseAsync() };

        private static AsyncUnaryCall<TResponse> CreateCall<TResponse>(TResponse response) =>
            new(
                Task.FromResult(response),
                Task.FromResult(new Metadata()),
                () => new Status(StatusCode.OK, string.Empty),
                () => new Metadata(),
                () => { });

        private static AsyncUnaryCall<TResponse> CreateCall<TResponse>(Task<TResponse> responseTask) =>
            new(
                responseTask,
                Task.FromResult(new Metadata()),
                () => new Status(StatusCode.OK, string.Empty),
                () => new Metadata(),
                () => { });

        private static AsyncUnaryCall<TResponse> CreateFailedCall<TResponse>(Exception exception) =>
            new(
                Task.FromException<TResponse>(exception),
                Task.FromResult(new Metadata()),
                () => new Status(StatusCode.OK, string.Empty),
                () => new Metadata(),
                () => { });
    }
}
