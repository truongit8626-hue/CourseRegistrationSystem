using System.Security.Cryptography;
using CourseCapacity.Service.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;

namespace CourseCapacity.Tests.Infrastructure;

public sealed class SqlServerFixture : IAsyncLifetime
{
    private MsSqlContainer? _container;

    public CourseCapacityWebApplicationFactory Factory { get; private set; } = null!;

    public string ConnectionString { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        try
        {
            var databaseName = $"CourseCapacityTests_{Guid.NewGuid():N}";
            var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04")
                .WithDatabase(databaseName)
                .WithPassword(CreateStrongPassword())
                .Build();

            _container = container;
            await container.StartAsync();

            ConnectionString = container.GetConnectionString();

            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlServer(ConnectionString)
                .Options;

            await using (var dbContext = new ApplicationDbContext(options))
            {
                await dbContext.Database.MigrateAsync();
            }

            Factory = new CourseCapacityWebApplicationFactory(ConnectionString);
        }
        catch (Exception initializationException)
        {
            try
            {
                await DisposeResourcesAsync();
            }
            catch (Exception cleanupException)
            {
                initializationException.Data["FixtureCleanupException"] = cleanupException;
            }

            throw;
        }
    }

    public IServiceScope CreateScope()
    {
        ObjectDisposedException.ThrowIf(_container is null, this);
        return Factory.Services.CreateScope();
    }

    public async Task DisposeAsync()
    {
        await DisposeResourcesAsync();
    }

    private async Task DisposeResourcesAsync()
    {
        var factory = Factory;
        Factory = null!;

        try
        {
            factory?.Dispose();
        }
        finally
        {
            var container = _container;
            _container = null;

            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }
    }

    private static string CreateStrongPassword()
    {
        return $"Aa1!{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))}";
    }
}
