namespace Registration.API.Services;

public sealed class StudentNotFoundException(int studentId)
    : Exception($"Student with ID {studentId} was not found.");

public sealed class RegistrationNotFoundException(int registrationId)
    : Exception($"Registration with ID {registrationId} was not found.");

public sealed class InvalidRegistrationStateException(int registrationId, int status)
    : Exception($"Registration {registrationId} has unsupported status {status}.");

public sealed class DuplicateRegistrationException(int studentId, int courseSectionId)
    : Exception(
        $"Student with ID {studentId} already has a non-cancelled registration " +
        $"for course section {courseSectionId}.");

public sealed class MultipleNonTerminalRegistrationsException(int studentId, int courseSectionId)
    : Exception(
        $"Multiple non-terminal registrations exist for student {studentId} " +
        $"and course section {courseSectionId}.");

public sealed class CourseSectionNotFoundException(int courseSectionId)
    : Exception($"Course section with ID {courseSectionId} was not found.");

public sealed class CourseSectionFullException(int courseSectionId)
    : Exception($"Course section with ID {courseSectionId} has no available seats.");

public sealed class CapacityServiceUnavailableException : Exception
{
    public CapacityServiceUnavailableException(string message)
        : base(message)
    {
    }

    public CapacityServiceUnavailableException(Exception innerException)
        : base("The course capacity service could not complete the request.", innerException)
    {
    }
}

public sealed class InvalidCapacityReservationException(int courseSectionId)
    : Exception(
        $"The reservation could not be used for course section {courseSectionId}.");

public sealed class CapacityReservationNotFoundException(Guid reservationId)
    : Exception($"Capacity reservation {reservationId} was not found.");

public sealed class ReservationAlreadyReleasedException(int courseSectionId)
    : Exception(
        $"The reservation for course section {courseSectionId} has already been released.");
