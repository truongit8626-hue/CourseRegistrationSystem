using CourseCapacity.Service.Data;
using CourseCapacity.Service.Models;
using CourseCapacity.Tests.Infrastructure;
using CourseCapacity.Tests.Protos;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourseCapacity.Tests;

public sealed class ReleaseSeatIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    [Fact]
    public async Task ReleaseSeat_WithReservedReservation_ShouldReleaseSeat()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 2);
        var reservationId = Guid.NewGuid();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var reserveResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });
        Assert.True(reserveResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, reserveResponse.ResultCode);

        var releaseResponse = await client.ReleaseSeatAsync(new ReleaseSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });

        Assert.True(releaseResponse.Success);

        var state = await ReadStateAsync(courseSectionId, reservationId);
        Assert.Equal(2, state.RegisteredCount);
        var reservation = Assert.IsType<CapacityReservation>(state.Reservation);
        Assert.Equal(courseSectionId, reservation.CourseSectionId);
        Assert.Equal(2, reservation.Status);
        Assert.NotNull(reservation.ReleasedAt);
    }

    [Fact]
    public async Task ReleaseSeat_WithSameReservationId_ShouldBeIdempotent()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 1);
        var reservationId = Guid.NewGuid();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var reserveResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });
        Assert.True(reserveResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, reserveResponse.ResultCode);

        var firstReleaseResponse = await client.ReleaseSeatAsync(new ReleaseSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });

        Assert.True(firstReleaseResponse.Success);

        var stateAfterFirstRelease = await ReadStateAsync(courseSectionId, reservationId);
        Assert.Equal(1, stateAfterFirstRelease.RegisteredCount);
        var reservationAfterFirstRelease = Assert.IsType<CapacityReservation>(
            stateAfterFirstRelease.Reservation);
        Assert.Equal(2, reservationAfterFirstRelease.Status);
        Assert.NotNull(reservationAfterFirstRelease.ReleasedAt);
        var firstReleasedAt = reservationAfterFirstRelease.ReleasedAt;

        var secondReleaseResponse = await client.ReleaseSeatAsync(new ReleaseSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });

        Assert.True(secondReleaseResponse.Success);

        var stateAfterSecondRelease = await ReadStateAsync(courseSectionId, reservationId);
        Assert.Equal(1, stateAfterSecondRelease.RegisteredCount);
        var reservationAfterSecondRelease = Assert.IsType<CapacityReservation>(
            stateAfterSecondRelease.Reservation);
        Assert.Equal(2, reservationAfterSecondRelease.Status);
        Assert.Equal(firstReleasedAt, reservationAfterSecondRelease.ReleasedAt);
    }

    [Fact]
    public async Task ReleaseSeat_WithNonexistentReservationId_ShouldFail()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 2);
        var reservationId = Guid.NewGuid();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var response = await client.ReleaseSeatAsync(new ReleaseSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });

        Assert.False(response.Success);

        var state = await ReadStateAsync(courseSectionId, reservationId);
        Assert.Equal(2, state.RegisteredCount);
        Assert.Null(state.Reservation);
    }

    [Fact]
    public async Task ReleaseSeat_WithWrongCourseSectionId_ShouldFail()
    {
        var sectionAId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 1);
        var sectionBId = await SeedCourseSectionAsync(capacity: 4, registeredCount: 2);
        var reservationId = Guid.NewGuid();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var reserveResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = sectionAId,
            ReservationId = reservationId.ToString()
        });
        Assert.True(reserveResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, reserveResponse.ResultCode);

        var response = await client.ReleaseSeatAsync(new ReleaseSeatRequest
        {
            CourseSectionId = sectionBId,
            ReservationId = reservationId.ToString()
        });

        Assert.False(response.Success);

        var sectionAState = await ReadStateAsync(sectionAId, reservationId);
        var sectionBState = await ReadStateAsync(sectionBId, reservationId);
        Assert.Equal(2, sectionAState.RegisteredCount);
        Assert.Equal(2, sectionBState.RegisteredCount);

        var reservation = Assert.IsType<CapacityReservation>(sectionAState.Reservation);
        Assert.Equal(sectionAId, reservation.CourseSectionId);
        Assert.Equal(1, reservation.Status);
        Assert.Null(reservation.ReleasedAt);
        Assert.Null(sectionBState.Reservation);
    }

    [Fact]
    public async Task ReleaseSeat_WithInvalidReservationId_ShouldReturnInvalidArgument()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 1);
        var existingReservationId = Guid.NewGuid();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var reserveResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = existingReservationId.ToString()
        });
        Assert.True(reserveResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, reserveResponse.ResultCode);

        var stateBeforeInvalidRelease = await ReadStateAsync(courseSectionId, existingReservationId);
        Assert.Equal(2, stateBeforeInvalidRelease.RegisteredCount);
        var reservationBeforeInvalidRelease = Assert.IsType<CapacityReservation>(
            stateBeforeInvalidRelease.Reservation);
        Assert.Equal(1, reservationBeforeInvalidRelease.Status);
        Assert.Null(reservationBeforeInvalidRelease.ReleasedAt);

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.ReleaseSeatAsync(new ReleaseSeatRequest
            {
                CourseSectionId = courseSectionId,
                ReservationId = Guid.Empty.ToString()
            }));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);

        var stateAfterInvalidRelease = await ReadStateAsync(courseSectionId, existingReservationId);
        Assert.Equal(stateBeforeInvalidRelease.RegisteredCount, stateAfterInvalidRelease.RegisteredCount);
        var reservationAfterInvalidRelease = Assert.IsType<CapacityReservation>(
            stateAfterInvalidRelease.Reservation);
        Assert.Equal(reservationBeforeInvalidRelease.CourseSectionId,
            reservationAfterInvalidRelease.CourseSectionId);
        Assert.Equal(reservationBeforeInvalidRelease.Status, reservationAfterInvalidRelease.Status);
        Assert.Equal(reservationBeforeInvalidRelease.ReleasedAt, reservationAfterInvalidRelease.ReleasedAt);
    }

    [Fact]
    public async Task ReleaseSeat_ConcurrentRequestsForSameReservation_ShouldReleaseExactlyOnceAndBeIdempotent()
    {
        const int requestCount = 12;
        var courseSectionId = await SeedCourseSectionAsync(capacity: 5, registeredCount: 2);
        var reservationId = Guid.NewGuid();

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);
        var reserveResponse = await client.ReserveSeatAsync(new ReserveSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });
        Assert.True(reserveResponse.Success);
        Assert.Equal(ReserveSeatResultCode.Success, reserveResponse.ResultCode);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRequests = Enumerable.Range(0, requestCount)
            .Select(async _ =>
            {
                await startGate.Task;
                return await client.ReleaseSeatAsync(new ReleaseSeatRequest
                {
                    CourseSectionId = courseSectionId,
                    ReservationId = reservationId.ToString()
                });
            })
            .ToArray();

        startGate.SetResult();
        var releaseResponses = await Task.WhenAll(releaseRequests);

        Assert.All(releaseResponses, response => Assert.True(response.Success));

        var stateAfterConcurrentReleases = await ReadStateAsync(courseSectionId, reservationId);
        Assert.Equal(2, stateAfterConcurrentReleases.RegisteredCount);
        var reservationAfterConcurrentReleases = Assert.IsType<CapacityReservation>(
            stateAfterConcurrentReleases.Reservation);
        Assert.Equal(2, reservationAfterConcurrentReleases.Status);
        Assert.NotNull(reservationAfterConcurrentReleases.ReleasedAt);
        var releasedAt = reservationAfterConcurrentReleases.ReleasedAt;

        var repeatedReleaseResponse = await client.ReleaseSeatAsync(new ReleaseSeatRequest
        {
            CourseSectionId = courseSectionId,
            ReservationId = reservationId.ToString()
        });

        Assert.True(repeatedReleaseResponse.Success);

        var stateAfterRepeatedRelease = await ReadStateAsync(courseSectionId, reservationId);
        Assert.Equal(2, stateAfterRepeatedRelease.RegisteredCount);
        var reservationAfterRepeatedRelease = Assert.IsType<CapacityReservation>(
            stateAfterRepeatedRelease.Reservation);
        Assert.Equal(2, reservationAfterRepeatedRelease.Status);
        Assert.Equal(releasedAt, reservationAfterRepeatedRelease.ReleasedAt);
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

    private async Task<DatabaseState> ReadStateAsync(int courseSectionId, Guid reservationId)
    {
        using var scope = fixture.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var section = await dbContext.CourseSections
            .AsNoTracking()
            .SingleAsync(item => item.Id == courseSectionId);
        var reservation = await dbContext.CapacityReservations
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.ReservationId == reservationId
                && item.CourseSectionId == courseSectionId);

        return new DatabaseState(section.RegisteredCount, reservation);
    }

    private sealed record DatabaseState(int RegisteredCount, CapacityReservation? Reservation);
}
