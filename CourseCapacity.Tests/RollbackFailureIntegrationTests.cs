using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using CourseCapacity.Service.Data;
using CourseCapacity.Service.Models;
using CourseCapacity.Service.Protos;
using CourseCapacity.Service.Services;
using CourseCapacity.Tests.Infrastructure;
using Grpc.Core;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CourseCapacity.Tests;

public sealed class RollbackFailureIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    [Fact]
    public async Task ReserveSeat_WhenDuplicateKeyRollbackFails_ReturnsInternalWithoutRetryOrFurtherSql()
    {
        var triggerName = $"TR_ReserveRollbackFailure_{Guid.NewGuid():N}";
        Exception? testException = null;

        try
        {
            var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 1);
            var reservationId = Guid.NewGuid();
            await CreateDuplicateKeyTriggerAsync(triggerName);

            var probe = new RollbackFailureProbe();
            var transactionInterceptor = new RollbackFailureTransactionInterceptor(probe);
            var commandInterceptor = new CommandsAfterRollbackInterceptor(probe);
            var logger = new CapturingLogger<CourseCapacityGrpcService>();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlServer(fixture.ConnectionString)
                .AddInterceptors(transactionInterceptor, commandInterceptor)
                .Options;

            ReserveSeatResponse response;
            await using (var dbContext = new ApplicationDbContext(options))
            {
                var service = new CourseCapacityGrpcService(dbContext, logger);
                response = await service.ReserveSeat(
                    new ReserveSeatRequest
                    {
                        CourseSectionId = courseSectionId,
                        ReservationId = reservationId.ToString()
                    },
                    new TestServerCallContext());
            }

            Assert.False(response.Success);
            Assert.Equal(ReserveSeatResultCode.InternalError, response.ResultCode);
            Assert.Equal(1, probe.TransactionStartCount);
            Assert.Equal(0, probe.TransactionStartsAfterRollbackFailure);
            Assert.Equal(1, probe.RollbackFailureCount);
            Assert.Equal(0, probe.SqlCommandsAfterRollbackFailure);
            Assert.Contains(logger.Exceptions, exception => exception is DbUpdateException);
            Assert.Contains(logger.Exceptions, IsSqlServerDuplicateKeyException);
            Assert.Contains(logger.Exceptions, exception =>
                exception is InvalidOperationException
                && exception.Message == RollbackFailureTransactionInterceptor.InjectedFailureMessage);

            await using var verificationContext = CreateVerificationContext();
            var section = await verificationContext.CourseSections
                .AsNoTracking()
                .SingleAsync(item => item.Id == courseSectionId);
            var reservations = await verificationContext.CapacityReservations
                .AsNoTracking()
                .Where(item => item.ReservationId == reservationId)
                .ToListAsync();

            Assert.Equal(1, section.RegisteredCount);
            Assert.Empty(reservations);
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            try
            {
                await DropTriggerAsync(triggerName);
            }
            catch when (testException is not null)
            {
                // Preserve the setup or test failure; cleanup was still attempted.
            }
        }
    }

    private static bool IsSqlServerDuplicateKeyException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sqlException && sqlException.Number is 2601 or 2627)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<int> SeedCourseSectionAsync(int capacity, int registeredCount)
    {
        var uniqueId = Guid.NewGuid().ToString("N");
        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var courseSection = new CourseSection
        {
            CourseCode = $"C{uniqueId[..12]}",
            CourseName = "Rollback failure test",
            SectionCode = $"S{uniqueId[..12]}",
            Semester = $"T{uniqueId[..12]}",
            Capacity = capacity,
            RegisteredCount = registeredCount,
            CreatedAt = DateTime.UtcNow
        };

        dbContext.CourseSections.Add(courseSection);
        await dbContext.SaveChangesAsync();
        return courseSection.Id;
    }

    private async Task CreateDuplicateKeyTriggerAsync(string triggerName)
    {
        ValidateTriggerName(triggerName);
        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
#pragma warning disable EF1002 // SQL identifiers cannot be parameterized; triggerName is validated as a GUID-derived identifier.
        await dbContext.Database.ExecuteSqlRawAsync($"""
            CREATE TRIGGER [dbo].[{triggerName}]
            ON [dbo].[CapacityReservations]
            AFTER INSERT
            AS
            BEGIN
                SET NOCOUNT ON;
                INSERT INTO [dbo].[CapacityReservations]
                    ([ReservationId], [CourseSectionId], [Status], [CreatedAt], [ReleasedAt])
                SELECT [ReservationId], [CourseSectionId], [Status], [CreatedAt], [ReleasedAt]
                FROM inserted;
            END;
            """);
#pragma warning restore EF1002
    }

    private async Task DropTriggerAsync(string triggerName)
    {
        ValidateTriggerName(triggerName);
        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
#pragma warning disable EF1002 // SQL identifiers cannot be parameterized; triggerName is validated as a GUID-derived identifier.
        await dbContext.Database.ExecuteSqlRawAsync(
            $"DROP TRIGGER IF EXISTS [dbo].[{triggerName}]");
#pragma warning restore EF1002
    }

    private static void ValidateTriggerName(string triggerName)
    {
        if (triggerName.Length != 58
            || !triggerName.StartsWith("TR_ReserveRollbackFailure_", StringComparison.Ordinal)
            || !Guid.TryParseExact(triggerName[26..], "N", out _))
        {
            throw new ArgumentException("Trigger name must use the test's GUID-based format.", nameof(triggerName));
        }
    }

    private ApplicationDbContext CreateVerificationContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer(fixture.ConnectionString)
            .Options;
        return new ApplicationDbContext(options);
    }

    private sealed class RollbackFailureProbe
    {
        public bool RollbackFailureObserved { get; set; }

        public int RollbackFailureCount { get; set; }

        public int TransactionStartCount { get; set; }

        public int TransactionStartsAfterRollbackFailure { get; set; }

        public int SqlCommandsAfterRollbackFailure { get; set; }
    }

    private sealed class RollbackFailureTransactionInterceptor(RollbackFailureProbe probe)
        : DbTransactionInterceptor
    {
        public const string InjectedFailureMessage = "Injected rollback failure for integration test.";

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            probe.TransactionStartCount++;
            if (probe.RollbackFailureObserved)
            {
                probe.TransactionStartsAfterRollbackFailure++;
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            probe.RollbackFailureObserved = true;
            probe.RollbackFailureCount++;
            return ValueTask.FromException<InterceptionResult>(
                new InvalidOperationException(InjectedFailureMessage));
        }
    }

    private sealed class CommandsAfterRollbackInterceptor(RollbackFailureProbe probe)
        : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            RecordIfAfterRollbackFailure();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            RecordIfAfterRollbackFailure();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            RecordIfAfterRollbackFailure();
            return ValueTask.FromResult(result);
        }

        private void RecordIfAfterRollbackFailure()
        {
            if (probe.RollbackFailureObserved)
            {
                probe.SqlCommandsAfterRollbackFailure++;
            }
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<Exception> Exceptions { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                Exceptions.Enqueue(exception);
            }
        }
    }

    private sealed class TestServerCallContext : ServerCallContext
    {
        protected override string MethodCore => "/coursecapacity.CourseCapacity/ReserveSeat";

        protected override string HostCore => "localhost";

        protected override string PeerCore => "test";

        protected override DateTime DeadlineCore => DateTime.MaxValue;

        protected override Metadata RequestHeadersCore => new();

        protected override CancellationToken CancellationTokenCore => CancellationToken.None;

        protected override Metadata ResponseTrailersCore => new();

        protected override Status StatusCore { get; set; } = new(StatusCode.OK, string.Empty);

        protected override WriteOptions? WriteOptionsCore { get; set; }

        protected override AuthContext AuthContextCore => null!;

        protected override IDictionary<object, object> UserStateCore { get; } = new Dictionary<object, object>();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;

        protected override ContextPropagationToken CreatePropagationTokenCore(
            [AllowNull] ContextPropagationOptions options) => throw new NotSupportedException();
    }
}
