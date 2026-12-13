using CourseCapacity.Service.Data;
using CourseCapacity.Service.Models;
using CourseCapacity.Tests.Infrastructure;
using CourseCapacity.Tests.Protos;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourseCapacity.Tests;

public sealed class CheckAvailabilityIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    [Fact]
    public async Task CheckAvailability_ReturnsCapacityAndRegisteredCount()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 50, registeredCount: 20);

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);

        var response = await client.CheckAvailabilityAsync(new CheckAvailabilityRequest
        {
            CourseSectionId = courseSectionId
        });

        Assert.True(response.Exists);
        Assert.Equal(50, response.Capacity);
        Assert.Equal(20, response.RegisteredCount);
        Assert.Equal(30, response.AvailableSeats);
    }

    [Fact]
    public async Task CheckAvailability_ReturnsZeroAvailableSeatsWhenFull()
    {
        var courseSectionId = await SeedCourseSectionAsync(capacity: 10, registeredCount: 10);

        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);

        var response = await client.CheckAvailabilityAsync(new CheckAvailabilityRequest
        {
            CourseSectionId = courseSectionId
        });

        Assert.True(response.Exists);
        Assert.Equal(10, response.Capacity);
        Assert.Equal(10, response.RegisteredCount);
        Assert.Equal(0, response.AvailableSeats);
    }

    [Fact]
    public async Task CheckAvailability_ReturnsNotFoundAndZeroCountsForMissingSection()
    {
        using var channel = CreateChannel();
        var client = new global::CourseCapacity.Tests.Protos.CourseCapacity.CourseCapacityClient(channel);

        var response = await client.CheckAvailabilityAsync(new CheckAvailabilityRequest
        {
            CourseSectionId = int.MaxValue
        });

        Assert.False(response.Exists);
        Assert.Equal(0, response.Capacity);
        Assert.Equal(0, response.RegisteredCount);
        Assert.Equal(0, response.AvailableSeats);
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
