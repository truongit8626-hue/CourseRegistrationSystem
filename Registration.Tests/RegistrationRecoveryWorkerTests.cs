using System.Collections.Concurrent;
using CourseCapacity.Service.Protos;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Registration.API.Contracts;
using Registration.API.Data;
using Registration.API.Models;
using Registration.API.Services;
using RegistrationEntity = Registration.API.Models.Registration;
using CapacityClient = CourseCapacity.Service.Protos.CourseCapacity.CourseCapacityClient;

namespace Registration.Tests;

public sealed class RegistrationRecoveryWorkerTests
{
    [Fact]
    public async Task RecoverBatchAsync_RoutesMaturePendingAndCancellingToExistingWorkflow()
    {
        var databaseName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        await using (var db = new ApplicationDbContext(options))
        {
            db.Students.Add(new Student
            {
                StudentCode = "recovery-student",
                FullName = "Recovery Student",
                Email = "recovery@test.local",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            var studentId = await db.Students.Select(student => student.Id).SingleAsync();
            db.Registrations.AddRange(
                new RegistrationEntity { StudentId = studentId, CourseSectionId = 1, ReservationId = Guid.NewGuid(), RegisteredAt = DateTime.UtcNow.AddMinutes(-10), Status = RegistrationEntity.Pending },
                new RegistrationEntity { StudentId = studentId, CourseSectionId = 2, ReservationId = Guid.NewGuid(), RegisteredAt = DateTime.UtcNow.AddMinutes(-10), Status = RegistrationEntity.Cancelling },
                new RegistrationEntity { StudentId = studentId, CourseSectionId = 3, ReservationId = Guid.NewGuid(), RegisteredAt = DateTime.UtcNow, Status = RegistrationEntity.Pending });
            await db.SaveChangesAsync();
        }

        var workflow = new RecordingWorkflow();
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddScoped(provider => new ApplicationDbContext(provider.GetRequiredService<DbContextOptions<ApplicationDbContext>>()));
        services.AddScoped<IRegistrationWorkflowService>(_ => workflow);
        await using var provider = services.BuildServiceProvider();
        var worker = new RegistrationRecoveryWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RegistrationRecoveryOptions { MinimumAge = TimeSpan.FromMinutes(2), BatchSize = 10 }),
            NullLogger<RegistrationRecoveryWorker>.Instance);

        await worker.RecoverBatchAsync();

        Assert.Empty(workflow.Created);
        Assert.Equal(new[] { 1 }, workflow.Recovered);
        Assert.Equal(new[] { 2 }, workflow.Cancelled);
    }

    [Fact]
    public async Task RecoverBatchAsync_RespectsBatchSize()
    {
        var databaseName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(databaseName).Options;
        await using (var db = new ApplicationDbContext(options))
        {
            var student = new Student { StudentCode = "batch-student", FullName = "Batch Student", Email = "batch@test.local", CreatedAt = DateTime.UtcNow };
            db.Students.Add(student);
            await db.SaveChangesAsync();
            db.Registrations.AddRange(Enumerable.Range(0, 3).Select(index => new RegistrationEntity
            {
                StudentId = student.Id,
                CourseSectionId = index + 1,
                ReservationId = Guid.NewGuid(),
                RegisteredAt = DateTime.UtcNow.AddHours(-1),
                Status = RegistrationEntity.Pending
            }));
            await db.SaveChangesAsync();
        }
        var workflow = new RecordingWorkflow();
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddScoped(provider => new ApplicationDbContext(provider.GetRequiredService<DbContextOptions<ApplicationDbContext>>()));
        services.AddScoped<IRegistrationWorkflowService>(_ => workflow);
        await using var provider = services.BuildServiceProvider();
        var worker = new RegistrationRecoveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RegistrationRecoveryOptions { MinimumAge = TimeSpan.FromMinutes(1), BatchSize = 2 }),
            NullLogger<RegistrationRecoveryWorker>.Instance);

        await worker.RecoverBatchAsync();

        Assert.Equal(2, workflow.Recovered.Count);
    }

    [Fact]
    public async Task RecoverBatchAsync_WhenPendingRegistrationIsCancelledAfterSelection_DoesNotCreateOrReserveAnotherRegistration()
    {
        var capacity = new FakeCapacityClient();
        await using var harness = await RecoveryHarness.CreateAsync(capacity);
        var registration = await harness.AddRegistrationAsync(
            RegistrationEntity.Pending,
            seedCapacityReservation: true);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(harness.DatabaseOptions);
        services.AddScoped(_ => new ApplicationDbContext(harness.DatabaseOptions));
        services.AddSingleton<CapacityClient>(capacity);
        services.AddScoped<RegistrationWorkflowService>();
        services.AddScoped<IRegistrationWorkflowService>(provider =>
            new CancelThenRecoverWorkflow(provider.GetRequiredService<IServiceScopeFactory>()));
        await using var provider = services.BuildServiceProvider();
        var worker = new RegistrationRecoveryWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RegistrationRecoveryOptions
            {
                MinimumAge = TimeSpan.FromMinutes(1),
                BatchSize = 10
            }),
            NullLogger<RegistrationRecoveryWorker>.Instance);

        await worker.RecoverBatchAsync();

        Assert.Equal(RegistrationEntity.Cancelled, await harness.ReadStatusAsync(registration.Id));
        Assert.Equal(1, await harness.ReadRegistrationCountAsync());
        Assert.Equal(0, capacity.ReserveCallCount);
        Assert.Equal(1, capacity.ReleaseCallCount);
        Assert.Equal(1, capacity.CapacityMutationCount);
    }

    [Fact]
    public async Task RecoverBatchAsync_UsesExistingWorkflowToActivatePendingAndCancelCancelling_AndSecondRunDoesNotMutateCapacityAgain()
    {
        var capacity = new FakeCapacityClient();
        await using var harness = await RecoveryHarness.CreateAsync(capacity);
        var pending = await harness.AddRegistrationAsync(RegistrationEntity.Pending, courseSectionId: 321);
        var cancelling = await harness.AddRegistrationAsync(RegistrationEntity.Cancelling, courseSectionId: 322, seedCapacityReservation: true);

        await harness.Worker.RecoverBatchAsync();
        await harness.Worker.RecoverBatchAsync();

        Assert.Equal(RegistrationEntity.Active, await harness.ReadStatusAsync(pending.Id));
        Assert.Equal(RegistrationEntity.Cancelled, await harness.ReadStatusAsync(cancelling.Id));
        Assert.Equal(pending.ReservationId!.Value.ToString(), Assert.Single(capacity.ReservedIds));
        Assert.Equal(cancelling.ReservationId!.Value.ToString(), Assert.Single(capacity.ReleasedIds));
        Assert.Equal(1, capacity.ReserveCallCount);
        Assert.Equal(1, capacity.ReleaseCallCount);
        Assert.Equal(2, capacity.CapacityMutationCount);
    }

    [Fact]
    public async Task RecoverBatchAsync_RetriesUncertainReserveAndReleaseWithSameIdsWithoutDuplicateCapacityMutation()
    {
        var capacity = new FakeCapacityClient
        {
            FailNextReserveAfterMutation = true,
            FailNextReleaseAfterMutation = true
        };
        await using var harness = await RecoveryHarness.CreateAsync(capacity);
        var pending = await harness.AddRegistrationAsync(RegistrationEntity.Pending, courseSectionId: 321);
        var cancelling = await harness.AddRegistrationAsync(RegistrationEntity.Cancelling, courseSectionId: 322, seedCapacityReservation: true);

        await harness.Worker.RecoverBatchAsync();
        Assert.Equal(RegistrationEntity.Pending, await harness.ReadStatusAsync(pending.Id));
        Assert.Equal(RegistrationEntity.Cancelling, await harness.ReadStatusAsync(cancelling.Id));

        await harness.Worker.RecoverBatchAsync();

        Assert.Equal(RegistrationEntity.Active, await harness.ReadStatusAsync(pending.Id));
        Assert.Equal(RegistrationEntity.Cancelled, await harness.ReadStatusAsync(cancelling.Id));
        Assert.Equal(new[] { pending.ReservationId!.Value.ToString(), pending.ReservationId.Value.ToString() }, capacity.ReservedIds);
        Assert.Equal(new[] { cancelling.ReservationId!.Value.ToString(), cancelling.ReservationId.Value.ToString() }, capacity.ReleasedIds);
        Assert.Equal(2, capacity.ReserveCallCount);
        Assert.Equal(2, capacity.ReleaseCallCount);
        Assert.Equal(2, capacity.CapacityMutationCount);
    }

    [Fact]
    public async Task RecoverBatchAsync_ContinuesAfterOneRegistrationFails()
    {
        var capacity = new FakeCapacityClient();
        await using var harness = await RecoveryHarness.CreateAsync(capacity);
        var failed = await harness.AddRegistrationAsync(RegistrationEntity.Pending, courseSectionId: 401);
        var successful = await harness.AddRegistrationAsync(RegistrationEntity.Pending, courseSectionId: 402);
        capacity.InternalErrorSections.Add(failed.CourseSectionId);

        await harness.Worker.RecoverBatchAsync();

        Assert.Equal(RegistrationEntity.Pending, await harness.ReadStatusAsync(failed.Id));
        Assert.Equal(RegistrationEntity.Active, await harness.ReadStatusAsync(successful.Id));
        Assert.Contains(successful.ReservationId!.Value.ToString(), capacity.ReservedIds);
    }

    [Fact]
    public async Task RecoverBatchAsync_RotatesPastRepeatedFailuresSoLaterRecordsAreNotStarved()
    {
        var capacity = new FakeCapacityClient();
        await using var harness = await RecoveryHarness.CreateAsync(capacity, batchSize: 2);
        var registrations = new List<RegistrationEntity>();
        for (var index = 0; index < 5; index++)
        {
            registrations.Add(await harness.AddRegistrationAsync(RegistrationEntity.Pending, courseSectionId: 500 + index));
        }

        foreach (var registration in registrations.Take(4))
        {
            capacity.InternalErrorSections.Add(registration.CourseSectionId);
        }

        await harness.Worker.RecoverBatchAsync();
        await harness.Worker.RecoverBatchAsync();
        await harness.Worker.RecoverBatchAsync();

        Assert.Equal(RegistrationEntity.Active, await harness.ReadStatusAsync(registrations[4].Id));
        Assert.Equal(RegistrationEntity.Pending, await harness.ReadStatusAsync(registrations[0].Id));
        Assert.Contains(registrations[4].ReservationId!.Value.ToString(), capacity.ReservedIds);
    }

    [Fact]
    public async Task RecoverBatchAsync_WhenOriginalCancelRequestIsStillReleasing_OldRegisteredAtCanCauseConcurrentRetryButCapacityIsReleasedOnce()
    {
        var releaseCoordinator = new TwoCallReleaseCoordinator();
        var capacity = new FakeCapacityClient(releaseCoordinator);
        await using var harness = await RecoveryHarness.CreateAsync(capacity, minimumAge: TimeSpan.FromHours(1));
        var registration = await harness.AddRegistrationAsync(
            RegistrationEntity.Active,
            registeredAt: DateTime.UtcNow.AddDays(-1),
            seedCapacityReservation: true);

        await using var requestScope = harness.Provider.CreateAsyncScope();
        var requestWorkflow = requestScope.ServiceProvider.GetRequiredService<IRegistrationWorkflowService>();
        var requestCancellation = requestWorkflow.CancelAsync(registration.Id);
        await releaseCoordinator.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await harness.Worker.RecoverBatchAsync();
        var response = await requestCancellation;

        Assert.Equal(RegistrationEntity.Cancelled, response.Status);
        Assert.Equal(RegistrationEntity.Cancelled, await harness.ReadStatusAsync(registration.Id));
        Assert.Equal(2, capacity.ReleaseCallCount);
        Assert.Equal(1, capacity.CapacityMutationCount);
    }

    [Fact]
    public async Task RecoverBatchAsync_TwoWorkersCompetingForPendingRegistrationActivateItAndReserveCapacityOnce()
    {
        var reserveCoordinator = new TwoCallCoordinator();
        var capacity = new FakeCapacityClient(reserveCoordinator: reserveCoordinator);
        await using var harness = await RecoveryHarness.CreateAsync(capacity);
        var registration = await harness.AddRegistrationAsync(RegistrationEntity.Pending);
        var secondWorker = harness.CreateWorker();

        await Task.WhenAll(
            harness.Worker.RecoverBatchAsync(),
            secondWorker.RecoverBatchAsync());

        Assert.Equal(RegistrationEntity.Active, await harness.ReadStatusAsync(registration.Id));
        Assert.Equal(2, capacity.ReserveCallCount);
        Assert.All(capacity.ReservedIds, reservationId =>
            Assert.Equal(registration.ReservationId!.Value.ToString(), reservationId));
        Assert.Equal(1, capacity.CapacityMutationCount);
        Assert.Equal(2, reserveCoordinator.ArrivalCount);
    }

    [Fact]
    public async Task RecoverBatchAsync_TwoWorkersCompetingForCancellingRegistrationCancelItAndReleaseCapacityOnce()
    {
        var releaseCoordinator = new TwoCallReleaseCoordinator();
        var capacity = new FakeCapacityClient(releaseCoordinator: releaseCoordinator);
        await using var harness = await RecoveryHarness.CreateAsync(capacity);
        var registration = await harness.AddRegistrationAsync(
            RegistrationEntity.Cancelling,
            seedCapacityReservation: true);
        var secondWorker = harness.CreateWorker();

        await Task.WhenAll(
            harness.Worker.RecoverBatchAsync(),
            secondWorker.RecoverBatchAsync());

        Assert.Equal(RegistrationEntity.Cancelled, await harness.ReadStatusAsync(registration.Id));
        Assert.Equal(2, capacity.ReleaseCallCount);
        Assert.All(capacity.ReleasedIds, reservationId =>
            Assert.Equal(registration.ReservationId!.Value.ToString(), reservationId));
        Assert.Equal(1, capacity.CapacityMutationCount);
        Assert.Equal(2, releaseCoordinator.ArrivalCount);
    }

    private sealed class RecordingWorkflow : IRegistrationWorkflowService
    {
        public List<CreateRegistrationRequest> Created { get; } = [];
        public List<int> Recovered { get; } = [];
        public List<int> Cancelled { get; } = [];

        public Task<RegistrationResponse> CreateAsync(CreateRegistrationRequest request, CancellationToken cancellationToken = default)
        {
            Created.Add(request);
            return Task.FromResult(new RegistrationResponse());
        }

        public Task RecoverPendingAsync(int registrationId, CancellationToken cancellationToken = default)
        {
            Recovered.Add(registrationId);
            return Task.CompletedTask;
        }

        public Task<RegistrationResponse> CancelAsync(int registrationId, CancellationToken cancellationToken = default)
        {
            Cancelled.Add(registrationId);
            return Task.FromResult(new RegistrationResponse());
        }
    }

    private sealed class RecoveryHarness : IAsyncDisposable
    {
        private readonly DbContextOptions<ApplicationDbContext> _dbOptions;
        private readonly int _studentId;

        private RecoveryHarness(ServiceProvider provider, DbContextOptions<ApplicationDbContext> dbOptions, int studentId, RegistrationRecoveryWorker worker)
        {
            Provider = provider;
            _dbOptions = dbOptions;
            _studentId = studentId;
            Worker = worker;
        }

        public ServiceProvider Provider { get; }

        public RegistrationRecoveryWorker Worker { get; }

        public RegistrationRecoveryWorker CreateWorker() => new(
            Provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RegistrationRecoveryOptions
            {
                MinimumAge = TimeSpan.FromMinutes(1),
                BatchSize = 50
            }),
            NullLogger<RegistrationRecoveryWorker>.Instance);

        public static async Task<RecoveryHarness> CreateAsync(
            FakeCapacityClient capacity,
            int batchSize = 50,
            TimeSpan? minimumAge = null)
        {
            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            int studentId;
            await using (var db = new ApplicationDbContext(dbOptions))
            {
                var student = new Student
                {
                    StudentCode = $"R{Guid.NewGuid():N}"[..20],
                    FullName = "Recovery Test Student",
                    Email = "recovery@test.local",
                    CreatedAt = DateTime.UtcNow
                };
                db.Students.Add(student);
                await db.SaveChangesAsync();
                studentId = student.Id;
            }

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(dbOptions);
            services.AddScoped(_ => new ApplicationDbContext(dbOptions));
            services.AddSingleton<CourseCapacity.Service.Protos.CourseCapacity.CourseCapacityClient>(capacity);
            services.AddScoped<IRegistrationWorkflowService, RegistrationWorkflowService>();
            var provider = services.BuildServiceProvider();
            var worker = new RegistrationRecoveryWorker(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new RegistrationRecoveryOptions
                {
                    MinimumAge = minimumAge ?? TimeSpan.FromMinutes(1),
                    BatchSize = batchSize
                }),
                NullLogger<RegistrationRecoveryWorker>.Instance);
            return new RecoveryHarness(provider, dbOptions, studentId, worker);
        }

        public async Task<RegistrationEntity> AddRegistrationAsync(
            int status,
            int courseSectionId = 321,
            DateTime? registeredAt = null,
            bool seedCapacityReservation = false)
        {
            var registration = new RegistrationEntity
            {
                StudentId = _studentId,
                CourseSectionId = courseSectionId,
                ReservationId = Guid.NewGuid(),
                RegisteredAt = registeredAt ?? DateTime.UtcNow.AddHours(-2),
                Status = status
            };
            await using var db = new ApplicationDbContext(_dbOptions);
            db.Registrations.Add(registration);
            await db.SaveChangesAsync();
            if (seedCapacityReservation)
            {
                capacitySeed(registration.ReservationId!.Value);
            }

            return registration;

            void capacitySeed(Guid reservationId) => ((FakeCapacityClient)Provider
                .GetRequiredService<CourseCapacity.Service.Protos.CourseCapacity.CourseCapacityClient>())
                .SeedReserved(reservationId.ToString());
        }

        public async Task<int> ReadStatusAsync(int registrationId)
        {
            await using var db = new ApplicationDbContext(_dbOptions);
            return await db.Registrations.Where(item => item.Id == registrationId)
                .Select(item => item.Status)
                .SingleAsync();
        }

        public async Task<int> ReadRegistrationCountAsync()
        {
            await using var db = new ApplicationDbContext(_dbOptions);
            return await db.Registrations.CountAsync();
        }

        public DbContextOptions<ApplicationDbContext> DatabaseOptions => _dbOptions;

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private sealed class CancelThenRecoverWorkflow(IServiceScopeFactory scopeFactory)
        : IRegistrationWorkflowService
    {
        public Task<RegistrationResponse> CreateAsync(
            CreateRegistrationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Recovery must not create registrations.");

        public async Task RecoverPendingAsync(int registrationId, CancellationToken cancellationToken = default)
        {
            await using (var cancellationScope = scopeFactory.CreateAsyncScope())
            {
                var workflow = cancellationScope.ServiceProvider
                    .GetRequiredService<RegistrationWorkflowService>();
                await workflow.CancelAsync(registrationId, cancellationToken);
            }

            await using var recoveryScope = scopeFactory.CreateAsyncScope();
            var recoveryWorkflow = recoveryScope.ServiceProvider
                .GetRequiredService<RegistrationWorkflowService>();
            await recoveryWorkflow.RecoverPendingAsync(registrationId, cancellationToken);
        }

        public Task<RegistrationResponse> CancelAsync(
            int registrationId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("This test only routes pending recovery.");
    }

    private sealed class FakeCapacityClient(
        TwoCallReleaseCoordinator? releaseCoordinator = null,
        TwoCallCoordinator? reserveCoordinator = null) : CapacityClient
    {
        private readonly ConcurrentDictionary<string, byte> _reserved = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _released = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _reserveIds = new();
        private readonly ConcurrentQueue<string> _releaseIds = new();
        private int _reserveCalls;
        private int _releaseCalls;
        private int _mutations;
        private int _failReserveOnce;
        private int _failReleaseOnce;

        public int ReserveCallCount => Volatile.Read(ref _reserveCalls);
        public int ReleaseCallCount => Volatile.Read(ref _releaseCalls);
        public int CapacityMutationCount => Volatile.Read(ref _mutations);
        public bool FailNextReserveAfterMutation { init => _failReserveOnce = value ? 1 : 0; }
        public bool FailNextReleaseAfterMutation { init => _failReleaseOnce = value ? 1 : 0; }
        public HashSet<int> InternalErrorSections { get; } = [];
        public string[] ReservedIds => _reserveIds.ToArray();
        public string[] ReleasedIds => _releaseIds.ToArray();

        public void SeedReserved(string reservationId)
        {
            _reserved.TryAdd(reservationId, 0);
        }

        public override AsyncUnaryCall<CheckAvailabilityResponse> CheckAvailabilityAsync(CheckAvailabilityRequest request, CallOptions options) =>
            Completed(new CheckAvailabilityResponse { Exists = true, AvailableSeats = 1 });

        public override AsyncUnaryCall<ReserveSeatResponse> ReserveSeatAsync(ReserveSeatRequest request, CallOptions options)
        {
            Interlocked.Increment(ref _reserveCalls);
            _reserveIds.Enqueue(request.ReservationId);
            if (InternalErrorSections.Contains(request.CourseSectionId))
            {
                return Completed(new ReserveSeatResponse { ResultCode = ReserveSeatResultCode.InternalError });
            }

            if (_released.ContainsKey(request.ReservationId))
            {
                return Completed(new ReserveSeatResponse { ResultCode = ReserveSeatResultCode.ReservationAlreadyReleased });
            }

            if (_reserved.TryAdd(request.ReservationId, 0))
            {
                Interlocked.Increment(ref _mutations);
            }

            if (reserveCoordinator is not null)
            {
                return Completed(ReserveAfterBothCallsAsync(request.ReservationId));
            }

            if (Interlocked.Exchange(ref _failReserveOnce, 0) == 1)
            {
                return Failed<ReserveSeatResponse>(new RpcException(new Status(StatusCode.Unavailable, "uncertain reserve")));
            }

            return Completed(new ReserveSeatResponse { ResultCode = ReserveSeatResultCode.Success });
        }

        private async Task<ReserveSeatResponse> ReserveAfterBothCallsAsync(string reservationId)
        {
            await reserveCoordinator!.ArriveAsync();
            if (Interlocked.Exchange(ref _failReserveOnce, 0) == 1)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "uncertain reserve"));
            }

            return new ReserveSeatResponse { ResultCode = _released.ContainsKey(reservationId)
                ? ReserveSeatResultCode.ReservationAlreadyReleased
                : ReserveSeatResultCode.Success };
        }

        public override AsyncUnaryCall<ReleaseSeatResponse> ReleaseSeatAsync(ReleaseSeatRequest request, CallOptions options)
        {
            Interlocked.Increment(ref _releaseCalls);
            _releaseIds.Enqueue(request.ReservationId);
            return Completed(ReleaseAsync(request.ReservationId));
        }

        private async Task<ReleaseSeatResponse> ReleaseAsync(string reservationId)
        {
            if (releaseCoordinator is not null)
            {
                await releaseCoordinator.ArriveAsync();
            }

            var result = _reserved.TryRemove(reservationId, out _)
                ? ReleaseSeatResultCode.Success
                : ReleaseSeatResultCode.ReservationAlreadyReleased;
            if (result == ReleaseSeatResultCode.Success)
            {
                _released.TryAdd(reservationId, 0);
                Interlocked.Increment(ref _mutations);
            }

            if (Interlocked.Exchange(ref _failReleaseOnce, 0) == 1)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "uncertain release"));
            }

            return new ReleaseSeatResponse { ResultCode = result };
        }

        private static AsyncUnaryCall<T> Completed<T>(T response) => new(
            Task.FromResult(response), Task.FromResult(new Metadata()),
            () => new Status(StatusCode.OK, string.Empty), () => new Metadata(), () => { });

        private static AsyncUnaryCall<T> Completed<T>(Task<T> response) => new(
            response, Task.FromResult(new Metadata()),
            () => new Status(StatusCode.OK, string.Empty), () => new Metadata(), () => { });

        private static AsyncUnaryCall<T> Failed<T>(Exception exception) => Completed(Task.FromException<T>(exception));
    }

    private sealed class TwoCallReleaseCoordinator
    {
        private int _arrivals;
        private readonly TaskCompletionSource _bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ArrivalCount => Volatile.Read(ref _arrivals);

        public TaskCompletionSource FirstCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ArriveAsync()
        {
            var count = Interlocked.Increment(ref _arrivals);
            if (count == 1)
            {
                FirstCallStarted.TrySetResult();
            }
            if (count == 2)
            {
                _bothArrived.TrySetResult();
            }
            await _bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class TwoCallCoordinator
    {
        private int _arrivals;
        private readonly TaskCompletionSource _bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ArrivalCount => Volatile.Read(ref _arrivals);

        public async Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrivals) == 2)
            {
                _bothArrived.TrySetResult();
            }

            await _bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
