namespace Registration.API.Models;

public class Student
{
    public int Id { get; set; }

    public required string StudentCode { get; set; }

    public required string FullName { get; set; }

    public required string Email { get; set; }

    public DateTime CreatedAt { get; set; }

    public ICollection<Registration> Registrations { get; set; } = new List<Registration>();
}
