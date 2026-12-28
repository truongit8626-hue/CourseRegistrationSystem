using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Registration.API.Contracts;
using Registration.API.Controllers;
using Registration.API.Services;

namespace Registration.Tests;

public class RegistrationsControllerTests
{
    [Fact]
    public async Task CreateAsync_WhenServiceSucceeds_Returns201AndPassesCancellationToken()
    {
        var request = new CreateRegistrationRequest { StudentId = 12, CourseSectionId = 34 };
        var expectedResponse = new RegistrationResponse
        {
            Id = 56,
            StudentId = request.StudentId,
            CourseSectionId = request.CourseSectionId,
            Status = 1,
            RegisteredAt = DateTime.UtcNow
        };
        var service = new StubRegistrationWorkflowService((_, _) =>
            Task.FromResult(expectedResponse));
        var controller = CreateController(service);
        using var cancellationSource = new CancellationTokenSource();

        var result = await controller.CreateAsync(request, cancellationSource.Token);

        var created = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status201Created, created.StatusCode);
        Assert.Same(expectedResponse, created.Value);
        Assert.Same(request, service.ReceivedRequest);
        Assert.Equal(cancellationSource.Token, service.ReceivedCancellationToken);
    }

    [Fact]
    public async Task CreateAsync_WhenStudentIsMissing_Returns404WithoutExceptionDetails()
    {
        var result = await CreateWithException(new StudentNotFoundException(12));

        AssertProblem(result, StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task CreateAsync_WhenCourseSectionIsMissing_Returns404WithoutExceptionDetails()
    {
        var result = await CreateWithException(new CourseSectionNotFoundException(34));

        AssertProblem(result, StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task CreateAsync_WhenRegistrationAlreadyExists_Returns409WithoutExceptionDetails()
    {
        var result = await CreateWithException(new DuplicateRegistrationException(12, 34));

        AssertProblem(result, StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task CreateAsync_WhenCapacityIsFull_Returns409WithoutExceptionDetails()
    {
        var result = await CreateWithException(new CourseSectionFullException(34));

        AssertProblem(result, StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task CreateAsync_WhenCapacityServiceIsUnavailable_Returns503WithoutExceptionDetails()
    {
        var result = await CreateWithException(
            new CapacityServiceUnavailableException("internal capacity error details"));

        AssertProblem(result, StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task CreateAsync_WhenUnexpectedExceptionOccurs_ReturnsGeneric500()
    {
        var result = await CreateWithException(new InvalidOperationException("private details"));

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status500InternalServerError, objectResult.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal("The registration could not be created.", problem.Title);
        Assert.Null(problem.Detail);
    }

    [Fact]
    public async Task CreateAsync_WhenMultipleNonTerminalRegistrationsExist_ReturnsGeneric500WithoutExceptionDetails()
    {
        var exception = new MultipleNonTerminalRegistrationsException(12, 34);
        try
        {
            throw exception;
        }
        catch (MultipleNonTerminalRegistrationsException caughtException)
        {
            exception = caughtException;
        }

        var result = await CreateWithException(exception);

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status500InternalServerError, objectResult.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal("Registration data is inconsistent and could not be processed.", problem.Title);
        Assert.Null(problem.Detail);

        var serializedResponse = JsonSerializer.Serialize(problem);
        Assert.DoesNotContain(exception.Message, serializedResponse, StringComparison.Ordinal);
        Assert.DoesNotContain(exception.StackTrace!, serializedResponse, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelAsync_WhenServiceSucceeds_Returns200AndPassesCancellationToken()
    {
        var response = new RegistrationResponse
        {
            Id = 56,
            StudentId = 12,
            CourseSectionId = 34,
            Status = 2,
            RegisteredAt = DateTime.UtcNow
        };
        var service = new StubRegistrationWorkflowService((_, _) => Task.FromResult(response))
        {
            CancelHandler = (_, _) => Task.FromResult(response)
        };
        var controller = CreateController(service);
        using var cancellationSource = new CancellationTokenSource();

        var result = await controller.CancelAsync(response.Id, cancellationSource.Token);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(response, ok.Value);
        Assert.Equal(response.Id, service.ReceivedRegistrationId);
        Assert.Equal(cancellationSource.Token, service.ReceivedCancelCancellationToken);
    }

    [Fact]
    public async Task CancelAsync_WhenRegistrationDoesNotExist_Returns404WithoutExceptionDetails()
    {
        var result = await CancelWithException(new RegistrationNotFoundException(56));

        AssertProblem(result, StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task CancelAsync_WhenCapacityServiceIsUnavailable_Returns503WithoutExceptionDetails()
    {
        var result = await CancelWithException(
            new CapacityServiceUnavailableException("private capacity details"));

        AssertProblem(result, StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task CancelAsync_WhenReservationCannotBeSafelyReleased_Returns409WithoutExceptionDetails()
    {
        var result = await CancelWithException(new CapacityReservationNotFoundException(Guid.NewGuid()));

        AssertProblem(result, StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task CancelAsync_WhenRegistrationIsAlreadyCancelled_Returns200()
    {
        var response = new RegistrationResponse
        {
            Id = 56,
            StudentId = 12,
            CourseSectionId = 34,
            Status = 2,
            RegisteredAt = DateTime.UtcNow
        };
        var service = new StubRegistrationWorkflowService((_, _) => Task.FromResult(response))
        {
            CancelHandler = (_, _) => Task.FromResult(response)
        };

        var result = await CreateController(service).CancelAsync(response.Id, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(response, ok.Value);
        Assert.Equal(1, service.CancelCallCount);
    }

    [Fact]
    public void CreateRegistrationRequest_RejectsNonPositiveIds()
    {
        var request = new CreateRegistrationRequest { StudentId = 0, CourseSectionId = -1 };
        var validationResults = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            request,
            new ValidationContext(request),
            validationResults,
            validateAllProperties: true);

        Assert.False(isValid);
        Assert.Equal(2, validationResults.Count);
    }

    private static RegistrationsController CreateController(IRegistrationWorkflowService service) =>
        new(service, NullLogger<RegistrationsController>.Instance);

    private static async Task<ActionResult<RegistrationResponse>> CreateWithException(Exception exception)
    {
        var service = new StubRegistrationWorkflowService((_, _) => Task.FromException<RegistrationResponse>(exception));
        var controller = CreateController(service);
        return await controller.CreateAsync(
            new CreateRegistrationRequest { StudentId = 12, CourseSectionId = 34 },
            CancellationToken.None);
    }

    private static async Task<ActionResult<RegistrationResponse>> CancelWithException(Exception exception)
    {
        var service = new StubRegistrationWorkflowService((_, _) =>
            Task.FromResult(new RegistrationResponse()))
        {
            CancelHandler = (_, _) => Task.FromException<RegistrationResponse>(exception)
        };
        return await CreateController(service).CancelAsync(56, CancellationToken.None);
    }

    private static void AssertProblem(ActionResult<RegistrationResponse> result, int expectedStatusCode)
    {
        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(expectedStatusCode, objectResult.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(expectedStatusCode, problem.Status);
        Assert.Null(problem.Detail);
    }

    private sealed class StubRegistrationWorkflowService(
        Func<CreateRegistrationRequest, CancellationToken, Task<RegistrationResponse>> handler)
        : IRegistrationWorkflowService
    {
        public Func<int, CancellationToken, Task<RegistrationResponse>>? CancelHandler { get; init; }

        public CreateRegistrationRequest? ReceivedRequest { get; private set; }

        public CancellationToken ReceivedCancellationToken { get; private set; }

        public int? ReceivedRegistrationId { get; private set; }

        public CancellationToken ReceivedCancelCancellationToken { get; private set; }

        public int CancelCallCount { get; private set; }

        public Task<RegistrationResponse> CreateAsync(
            CreateRegistrationRequest request,
            CancellationToken cancellationToken = default)
        {
            ReceivedRequest = request;
            ReceivedCancellationToken = cancellationToken;
            return handler(request, cancellationToken);
        }

        public Task<RegistrationResponse> CancelAsync(
            int registrationId,
            CancellationToken cancellationToken = default)
        {
            ReceivedRegistrationId = registrationId;
            ReceivedCancelCancellationToken = cancellationToken;
            CancelCallCount++;
            return CancelHandler is null
                ? throw new NotSupportedException("CancelAsync is not configured for this test.")
                : CancelHandler(registrationId, cancellationToken);
        }

        public Task RecoverPendingAsync(
            int registrationId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("RecoverPendingAsync is not configured for this test.");
    }
}
