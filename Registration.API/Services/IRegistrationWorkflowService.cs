using Registration.API.Contracts;

namespace Registration.API.Services;

public interface IRegistrationWorkflowService
{
    Task<RegistrationResponse> CreateAsync(
        CreateRegistrationRequest request,
        CancellationToken cancellationToken = default);

    Task RecoverPendingAsync(
        int registrationId,
        CancellationToken cancellationToken = default);

    Task<RegistrationResponse> CancelAsync(
        int registrationId,
        CancellationToken cancellationToken = default);
}
