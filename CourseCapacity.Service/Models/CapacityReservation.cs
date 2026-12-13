namespace CourseCapacity.Service.Models;

public class CapacityReservation
{
    public Guid ReservationId { get; set; }

    public int CourseSectionId { get; set; }

    public int Status { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? ReleasedAt { get; set; }

    public CourseSection CourseSection { get; set; } = null!;
}
