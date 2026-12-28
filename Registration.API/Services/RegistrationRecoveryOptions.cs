namespace Registration.API.Services;

public sealed class RegistrationRecoveryOptions
{
    public const string SectionName = "RegistrationRecovery";

    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan MinimumAge { get; set; } = TimeSpan.FromMinutes(2);

    public int BatchSize { get; set; } = 50;
}
