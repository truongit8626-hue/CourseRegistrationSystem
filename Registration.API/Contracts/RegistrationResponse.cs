namespace Registration.API.Contracts;

public class RegistrationResponse
{
    public int Id { get; set; }

    public int StudentId { get; set; }

    public int CourseSectionId { get; set; }

    public int Status { get; set; }

    public DateTime RegisteredAt { get; set; }
}
