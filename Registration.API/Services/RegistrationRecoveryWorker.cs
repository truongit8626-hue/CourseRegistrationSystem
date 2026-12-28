using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Registration.API.Data;
using Registration.API.Models;
using RegistrationEntity = Registration.API.Models.Registration;

namespace Registration.API.Services;

public sealed class RegistrationRecoveryWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RegistrationRecoveryOptions _options;
    private readonly ILogger<RegistrationRecoveryWorker> _logger;
    private int _lastCandidateId;

    public RegistrationRecoveryWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<RegistrationRecoveryOptions> options,
        ILogger<RegistrationRecoveryWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.ScanInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RecoverBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Registration recovery scan failed.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task RecoverBatchAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.UtcNow - _options.MinimumAge;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var workflow = scope.ServiceProvider.GetRequiredService<IRegistrationWorkflowService>();
        var eligibleRegistrations = dbContext.Registrations
            .AsNoTracking()
            .Where(registration => registration.RegisteredAt <= cutoff
                && (registration.Status == RegistrationEntity.Pending
                    || registration.Status == RegistrationEntity.Cancelling));

        var candidates = await eligibleRegistrations
            .Where(registration => registration.Id > _lastCandidateId)
            .OrderBy(registration => registration.Id)
            .Select(registration => new RecoveryCandidate(
                registration.Id,
                registration.StudentId,
                registration.CourseSectionId,
                registration.Status))
            .Take(_options.BatchSize)
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0 && _lastCandidateId != 0)
        {
            _lastCandidateId = 0;
            candidates = await eligibleRegistrations
                .OrderBy(registration => registration.Id)
                .Select(registration => new RecoveryCandidate(
                    registration.Id,
                    registration.StudentId,
                    registration.CourseSectionId,
                    registration.Status))
                .Take(_options.BatchSize)
                .ToListAsync(cancellationToken);
        }

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _lastCandidateId = candidate.Id;
            try
            {
                if (candidate.Status == RegistrationEntity.Pending)
                {
                    await workflow.CreateAsync(new Contracts.CreateRegistrationRequest
                    {
                        StudentId = candidate.StudentId,
                        CourseSectionId = candidate.CourseSectionId
                    }, cancellationToken);
                }
                else
                {
                    await workflow.CancelAsync(candidate.Id, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception,
                    "Recovery attempt failed for registration {RegistrationId} in status {RegistrationStatus}; it remains eligible for a later retry.",
                    candidate.Id,
                    candidate.Status);
            }
        }
    }

    private sealed record RecoveryCandidate(int Id, int StudentId, int CourseSectionId, int Status);
}
