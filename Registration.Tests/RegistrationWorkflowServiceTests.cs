using CourseCapacity.Service.Protos;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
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

    private sealed class FakeCourseCapacityClient(ReserveSeatResultCode resultCode) : CapacityClient
    {
        public int CheckAvailabilityCallCount { get; private set; }

        public int ReserveSeatCallCount { get; private set; }

        public string? ReceivedReservationId { get; private set; }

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
            return CreateCall(new ReserveSeatResponse { ResultCode = resultCode });
        }

        private static AsyncUnaryCall<TResponse> CreateCall<TResponse>(TResponse response) =>
            new(
                Task.FromResult(response),
                Task.FromResult(new Metadata()),
                () => new Status(StatusCode.OK, string.Empty),
                () => new Metadata(),
                () => { });
    }
}
