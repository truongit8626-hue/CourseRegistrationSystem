namespace Registration.API.Models;

public class Registration
{
    public const int Pending = 0;
    public const int Active = 1;
    public const int Cancelled = 2;
    public const int Cancelling = 3;

    public int Id { get; set; }

    public int StudentId { get; set; }

    public int CourseSectionId { get; set; }

    public Guid? ReservationId { get; set; }

    public DateTime RegisteredAt { get; set; }

    public int Status { get; set; }

    public Student Student { get; set; } = null!;
}
