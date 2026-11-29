namespace MattKotsenas.AppHost;

internal sealed class CertificatePreparationOptions
{
    public string? Hostname { get; set; }
    public string? ValidationRecordName { get; set; }
    public string? ApprovedValidationToken { get; set; }
    public string? ApprovedValidationRecordId { get; set; }
    public int? ApprovedValidationTtl { get; set; }
    public bool ExclusiveNamesConfirmed { get; set; }
    public TimeSpan ChallengeTimeout { get; set; } = TimeSpan.FromMinutes(5);
}
