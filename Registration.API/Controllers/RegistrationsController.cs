using Microsoft.AspNetCore.Mvc;
using Registration.API.Contracts;
using Registration.API.Services;

namespace Registration.API.Controllers;

[ApiController]
[Route("api/registrations")]
public sealed class RegistrationsController(
    IRegistrationWorkflowService registrationWorkflowService,
    ILogger<RegistrationsController> logger) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType(typeof(RegistrationResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RegistrationResponse>> CreateAsync(
        [FromBody] CreateRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await registrationWorkflowService.CreateAsync(request, cancellationToken);
            return StatusCode(StatusCodes.Status201Created, response);
        }
        catch (Exception exception) when (exception is StudentNotFoundException or CourseSectionNotFoundException)
        {
            return Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "The student or course section was not found.");
        }
        catch (Exception exception) when (exception is DuplicateRegistrationException
            or CourseSectionFullException
            or InvalidCapacityReservationException
            or ReservationAlreadyReleasedException)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The registration conflicts with the current registration or capacity state.");
        }
        catch (CapacityServiceUnavailableException)
        {
            return Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The course capacity service is temporarily unavailable.");
        }
        catch (MultipleNonTerminalRegistrationsException)
        {
            return Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "Registration data is inconsistent and could not be processed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to create a course registration.");
            return Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "The registration could not be created.");
        }
    }

    [HttpDelete("{id:int}")]
    [ProducesResponseType(typeof(RegistrationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RegistrationResponse>> CancelAsync(
        [FromRoute] int id,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await registrationWorkflowService.CancelAsync(id, cancellationToken);
            return Ok(response);
        }
        catch (RegistrationNotFoundException)
        {
            return Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "The registration was not found.");
        }
        catch (Exception exception) when (exception is InvalidRegistrationStateException
            or CapacityReservationNotFoundException
            or InvalidCapacityReservationException
            or ReservationAlreadyReleasedException)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The registration cannot be cancelled in its current capacity state.");
        }
        catch (CapacityServiceUnavailableException)
        {
            return Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The course capacity service is temporarily unavailable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to cancel registration {RegistrationId}.", id);
            return Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "The registration could not be cancelled.");
        }
    }
}
