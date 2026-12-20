using Registration.API.Contracts;

namespace Registration.API.Services;

public interface IRegistrationWorkflowService
{
    Task<RegistrationResponse> CreateAsync(
        CreateRegistrationRequest request,
        CancellationToken cancellationToken = default);
}
