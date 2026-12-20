using CourseCapacity.Service.Data;
using CourseCapacity.Service.Models;
using CourseCapacity.Tests.Infrastructure;
using CourseCapacity.Tests.Protos;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourseCapacity.Tests;

public sealed class ReserveSeatIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    [Fact]
    public async Task ReserveSeat_WithAvailableCapacity_ShouldReserveSeat()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 2);
        var reservationId = Guid.NewGuid().ToString();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var response = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId
        });

        Assert.True(response.Success);
        Assert.Equal(ReserveSeatResultCode.Success, response.ResultCode);
        Assert.Equal(2, response.AvailableSeats);

        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var section = await dbContext.CourseSections.SingleAsync(item => item.Id == courseSectionId);
        var reservations = await dbContext.CapacityReservations
            .Where(item => item.ReservationId == Guid.Parse(reservationId))
            .ToListAsync();

        Assert.Equal(3, section.RegisteredCount);
        var reservation = Assert.Single(reservations);
        Assert.Equal(courseSectionId, reservation.CourseSectionId);
        Assert.Equal(1, reservation.Status);
    }

    [Fact]
    public async Task ReserveSeat_WhenSectionIsFull_ShouldFail()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 2, registeredCount: 2);
        var reservationId = Guid.NewGuid();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var response = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });

        Assert.False(response.Success);
        Assert.Equal(ReserveSeatResultCode.CourseSectionFull, response.ResultCode);
        Assert.Equal(0, response.AvailableSeats);

        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var section = await dbContext.CourseSections.SingleAsync(item => item.Id == courseSectionId);
        var reservationCount = await dbContext.CapacityReservations
            .CountAsync(item => item.ReservationId == reservationId);

        Assert.Equal(2, section.RegisteredCount);
        Assert.Equal(0, reservationCount);
    }

    [Fact]
    public async Task ReserveSeat_WhenSectionDoesNotExist_ShouldReturnNotFoundResultCode()
    {
        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var response = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = int.MaxValue,
            ReservationId = Guid.NewGuid().ToString()
        });

        Assert.False(response.Success);
        Assert.Equal(ReserveSeatResultCode.CourseSectionNotFound, response.ResultCode);
    }

    [Fact]
    public async Task ReserveSeat_WithInvalidReservationId_ShouldReturnInvalidReservationResultCode()
    {
        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var response = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = 1,
            ReservationId = Guid.Empty.ToString()
        });

        Assert.False(response.Success);
        Assert.Equal(ReserveSeatResultCode.InvalidReservation, response.ResultCode);
    }

    [Fact]
    public async Task ReserveSeat_WithSameReservationId_ShouldBeIdempotent()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 1);
        var reservationId = Guid.NewGuid().ToString();
        var request = new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId
        };

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var firstResponse = await client.ReserveSeatAsync(request);
        var secondResponse = await client.ReserveSeatAsync(request);

        Assert.True(firstResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, firstResponse.ResultCode);
        Assert.True(secondResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, secondResponse.ResultCode);

        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var section = await dbContext.CourseSections.SingleAsync(item => item.Id == courseSectionId);
        var reservations = await dbContext.CapacityReservations
            .Where(item => item.ReservationId == Guid.Parse(reservationId))
            .ToListAsync();

        Assert.Equal(2, section.RegisteredCount);
        var reservation = Assert.Single(reservations);
        Assert.Equal(courseSectionId, reservation.CourseSectionId);
        Assert.Equal(1, reservation.Status);
    }

    [Fact]
    public async Task ReserveSeat_WithSameReservationIdForDifferentSection_ShouldFail()
    {
        var sectionAId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 1);
        var sectionBId = await SeedCourseSectionAsync(capacity: 4, registeredCount: 2);
        var reservationId = Guid.NewGuid().ToString();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var firstResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = sectionAId,
            ReservationId = reservationId
        });
        var secondResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = sectionBId,
            ReservationId = reservationId
        });

        Assert.True(firstResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, firstResponse.ResultCode);
        Assert.False(secondResponse.Success);
        Assert.Equal(ReserveSeatResultCode.InvalidReservation, secondResponse.ResultCode);

        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sectionA = await dbContext.CourseSections.SingleAsync(item => item.Id == sectionAId);
        var sectionB = await dbContext.CourseSections.SingleAsync(item => item.Id == sectionBId);
        var reservations = await dbContext.CapacityReservations
            .Where(item => item.ReservationId == Guid.Parse(reservationId))
            .ToListAsync();

        Assert.Equal(2, sectionA.RegisteredCount);
        Assert.Equal(2, sectionB.RegisteredCount);
        var reservation = Assert.Single(reservations);
        Assert.Equal(sectionAId, reservation.CourseSectionId);
        Assert.Equal(1, reservation.Status);
    }

    [Fact]
    public async Task ReserveSeat_WithReleasedReservationId_ShouldFail()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 1);
        var reservationId = Guid.NewGuid().ToString();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var reserveResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId
        });

        Assert.True(reserveResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, reserveResponse.ResultCode);

        var releaseResponse = await client.ReleaseSeatAsync(new ReleaseSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId
        });

        Assert.True(releaseResponse.Success);

        var reserveAgainResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId
        });

        Assert.False(reserveAgainResponse.Success);
        Assert.Equal(ReserveSeatResultCode.ReservationAlreadyReleased, reserveAgainResponse.ResultCode);

        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var section = await dbContext.CourseSections.SingleAsync(item => item.Id == courseSectionId);
        var reservations = await dbContext.CapacityReservations
            .Where(item => item.ReservationId == Guid.Parse(reservationId))
            .ToListAsync();

        Assert.Equal(1, section.RegisteredCount);
        var reservation = Assert.Single(reservations);
        Assert.Equal(courseSectionId, reservation.CourseSectionId);
        Assert.Equal(2, reservation.Status);
    }

    [Fact]
    public async Task ReserveSeat_ConcurrentRequestsForLastSeat_ShouldReserveExactlyOneSeat()
    {
        const int capacity = 5;
        const int requestCount = 12;
        var courseSectionId = await SeedCourseSectionAsync(capacity, registeredCount: capacity - 1);
        var reservationIds = Enumerable.Range(0, requestCount)
            .Select(_ => Guid.NewGuid())
            .ToArray();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = reservationIds.Select(async reservationId =>
        {
            await startGate.Task;
            return await client.ReserveSeatAsync(new ReserveSeatRequest
            {
                CourseSectionId = courseSectionId,
                ReservationId = reservationId.ToString()
            });
        }).ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(requests);

        Assert.Equal(1, responses.Count(response => response.Success));
        Assert.All(
            responses.Where(response => response.Success),
            response => Assert.Equal(ReserveSeatResultCode.Success, response.ResultCode));
        Assert.All(
            responses.Where(response => !response.Success),
            response => Assert.Equal(ReserveSeatResultCode.CourseSectionFull, response.ResultCode));

        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var section = await dbContext.CourseSections.SingleAsync(item => item.Id == courseSectionId);
        var reservations = await dbContext.CapacityReservations
            .Where(item => item.CourseSectionId == courseSectionId)
            .ToListAsync();

        Assert.True(section.RegisteredCount <= section.Capacity);
        Assert.Equal(capacity, section.RegisteredCount);
        var reservation = Assert.Single(reservations);
        Assert.Contains(reservation.ReservationId, reservationIds);
        Assert.Equal(1, reservation.Status);
    }

    private GrpcChannel CreateChannel() => GrpcChannel.ForAddress(
        "http://localhost",
        new GrpcChannelOptions { HttpHandler = fixture.Factory.Server.CreateHandler() });

    private async Task<int> SeedCourseSectionAsync(int capacity, int registeredCount)
    {
        var uniqueId = Guid.NewGuid().ToString("N");
        var courseCode = $"C{uniqueId[..12]}";
        var sectionCode = $"S{uniqueId[..12]}";
        var semester = $"T{uniqueId[..12]}";

        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var courseSection = new CourseSection
        {
            CourseCode = courseCode,
            CourseName = $"Integration test {uniqueId}",
            SectionCode = sectionCode,
            Semester = semester,
            Capacity = capacity,
            RegisteredCount = registeredCount,
            CreatedAt = DateTime.UtcNow
        };

        dbContext.CourseSections.Add(courseSection);
        await dbContext.SaveChangesAsync();
        return courseSection.Id;
    }
}
