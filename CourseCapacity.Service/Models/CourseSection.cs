namespace CourseCapacity.Service.Models;

public class CourseSection
{
    public int Id { get; set; }

    public required string CourseCode { get; set; }

    public required string CourseName { get; set; }

    public required string SectionCode { get; set; }

    public int Capacity { get; set; }

    public int RegisteredCount { get; set; }

    public required string Semester { get; set; }

    public DateTime CreatedAt { get; set; }
}
