using System.ComponentModel.DataAnnotations;

namespace Registration.API.Contracts;

public class CreateRegistrationRequest
{
    [Range(1, int.MaxValue)]
    public int StudentId { get; set; }

    [Range(1, int.MaxValue)]
    public int CourseSectionId { get; set; }
}
