using System.Text;
using Azure.Core;

namespace MattKotsenas.AppHost;

internal sealed class CertificatePreparation
{
    private readonly CertificatePreparationReader _reader;
    private readonly CertificatePreparationOptions _options;
    private readonly ResourceIdentifier _applicationId;
    private readonly string _configuredLocation;
    private readonly TimeSpan _pollInterval;
    private bool _wasReady;

    internal string Hostname { get; }
    internal string CertificateName { get; }
    internal string ZoneName { get; }
    internal string RecordName => _options.ValidationRecordName ?? "not-requested";
    internal ResourceIdentifier EnvironmentId { get; private set; } = null!;
    internal ResourceIdentifier CertificateId => new($"{EnvironmentId}/managedCertificates/{CertificateName}");
    internal ResourceIdentifier TxtId { get; }
    private ResourceIdentifier CnameId { get; }
    internal string Location { get; private set; } = string.Empty;
    internal bool CreateCertificate { get; private set; }
    internal bool RequiresDnsApproval { get; private set; }
    internal bool NeedsDnsWrite { get; private set; }
    internal string ChallengeToken { get; private set; } = string.Empty;
    internal string ChallengeTokenToPublish { get; private set; } = string.Empty;
    internal long ChallengeTtl { get; private set; } = 300;

    internal CertificatePreparation(
        CertificatePreparationReader reader,
        AzureDeploymentOptions azure,
        CertificatePreparationOptions options,
        string dnsGroup,
        TimeSpan? pollInterval = null)
    {
        _reader = reader;
        _options = options;
        _configuredLocation = azure.Location!;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        Hostname = BlogDomains.PublicHostnames.SingleOrDefault(h => string.Equals(h, options.Hostname, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("CertificatePreparation:Hostname must select one of the four blog hostnames.");
        if (!options.ExclusiveNamesConfirmed)
        {
            throw new InvalidOperationException("Coordinate exclusive use of the certificate and TXT names, then set CertificatePreparation:ExclusiveNamesConfirmed for this run.");
        }
        if (options.ChallengeTimeout <= TimeSpan.Zero || options.ChallengeTimeout > TimeSpan.FromMinutes(30))
        {
            throw new InvalidOperationException("CertificatePreparation:ChallengeTimeout must be greater than zero and at most 00:30:00.");
        }
        if (string.IsNullOrWhiteSpace(dnsGroup) || dnsGroup.Contains('/', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The DNS resource group must be a single non-empty Azure resource-group name.");
        }

        ZoneName = Hostname is BlogDomains.Blog or "www." + BlogDomains.Blog ? BlogDomains.Blog : BlogDomains.Root;
        CertificateName = Hostname == "www." + BlogDomains.Blog
            ? "managed-www-matt-kotsenas-com"
            : $"managed-{Hostname.Replace('.', '-')}-txt";
        _applicationId = new($"/subscriptions/{azure.SubscriptionId}/resourceGroups/{azure.ResourceGroup}/providers/Microsoft.App/containerApps/blog");
        var zoneId = $"/subscriptions/{azure.SubscriptionId}/resourceGroups/{dnsGroup}/providers/Microsoft.Network/dnsZones/{ZoneName}";
        // A token never supplies the owner. This input must come from confirmed provider instructions.
        if (options.ValidationRecordName is { } name && name != "@" &&
            (name.Length + ZoneName.Length + 1 > 253 || name.EndsWith('.') ||
             Uri.CheckHostName(name.Replace('_', 'a')) != UriHostNameType.Dns ||
             string.Equals(name, ZoneName, StringComparison.OrdinalIgnoreCase) ||
             name.EndsWith('.' + ZoneName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("CertificatePreparation:ValidationRecordName must be a relative DNS owner, not a FQDN.");
        }
        TxtId = new($"{zoneId}/TXT/{RecordName}");
        CnameId = new($"{zoneId}/CNAME/{RecordName}");
        if ((options.ApprovedValidationToken is not null || options.ApprovedValidationRecordId is not null ||
             options.ApprovedValidationTtl is not null) &&
            (string.IsNullOrEmpty(options.ApprovedValidationToken) ||
             !ResourceIdentifier.TryParse(options.ApprovedValidationRecordId, out var approvedId) ||
             !TxtId.Equals(approvedId) || options.ApprovedValidationTtl != 300))
        {
            throw new InvalidOperationException("Unattended approval requires the exact ApprovedValidationRecordId, ApprovedValidationTtl of 300, and ApprovedValidationToken.");
        }
    }

    internal async Task InspectAsync(CancellationToken cancellationToken)
    {
        var application = await _reader.GetApplicationAsync(_applicationId, cancellationToken);
        EnvironmentId = application.EnvironmentId;
        if (EnvironmentId.ResourceType != new ResourceType("Microsoft.App/managedEnvironments") ||
            !string.Equals(EnvironmentId.SubscriptionId, _applicationId.SubscriptionId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(EnvironmentId.ResourceGroupName, _applicationId.ResourceGroupName, StringComparison.OrdinalIgnoreCase) ||
            !application.Hostnames.Contains(Hostname, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The deployed blog must already declare this hostname and use an environment in the configured subscription and blog resource group.");
        }
        var environment = await _reader.GetEnvironmentAsync(EnvironmentId, cancellationToken);
        Location = environment.Location;
        if (!string.Equals(Location.Replace(" ", string.Empty, StringComparison.Ordinal),
                _configuredLocation.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Azure:Location differs from the deployed Container Apps environment.");
        }

        var certificate = await _reader.GetCertificateAsync(CertificateId, cancellationToken);
        VerifyCertificate(certificate);
        _wasReady = certificate?.State == "Succeeded";
        CreateCertificate = certificate is null;
        if (!_wasReady)
        {
            if (string.IsNullOrWhiteSpace(_options.ValidationRecordName))
            {
                throw new InvalidOperationException("A provider-confirmed CertificatePreparation:ValidationRecordName is required before requesting a certificate.");
            }
            RequiresDnsApproval = await InspectChallengeOwnerAsync(certificate?.Token, cancellationToken);
        }
    }

    internal async Task ConfirmAsync(CancellationToken cancellationToken)
    {
        var certificate = await _reader.GetCertificateAsync(CertificateId, cancellationToken);
        if (CreateCertificate && certificate is not null)
        {
            throw new InvalidOperationException("The certificate appeared after preflight. Stop and reconcile the competing operation; no create-only ARM guarantee exists.");
        }
        VerifyCertificate(certificate);
        if (!CreateCertificate && certificate is null || _wasReady && certificate?.State != "Succeeded")
        {
            throw new InvalidOperationException("The certificate changed after preflight. Stop and inspect its state.");
        }
        if (!_wasReady)
        {
            await InspectChallengeOwnerAsync(certificate?.Token, cancellationToken);
        }
    }

    internal async Task ReadChallengeAsync(Task provisioning, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.ChallengeTimeout);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (provisioning.IsFaulted || provisioning.IsCanceled)
                {
                    await provisioning;
                }
                var certificate = await _reader.GetCertificateAsync(CertificateId, deadline.Token);
                VerifyCertificate(certificate);
                if (certificate?.State == "Succeeded")
                {
                    return;
                }
                if (_wasReady)
                {
                    throw new InvalidOperationException("An issued certificate changed after confirmation; no challenge will be published.");
                }
                if (!string.IsNullOrWhiteSpace(certificate?.Token))
                {
                    if (Encoding.UTF8.GetByteCount(certificate.Token) > 255)
                    {
                        throw new InvalidOperationException("The returned TXT token exceeds a single DNS TXT string; no DNS changes were made.");
                    }
                    var needsWrite = await InspectChallengeOwnerAsync(certificate.Token, deadline.Token);
                    ChallengeToken = certificate.Token;
                    NeedsDnsWrite = needsWrite;
                    return;
                }
                await Task.Delay(_pollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No usable TXT challenge was read for {CertificateId}. Azure provisioning may still be active; inspect it before retrying.");
        }
    }

    internal async Task ApproveChallengeAsync(string approvedToken, CancellationToken cancellationToken)
    {
        if (!NeedsDnsWrite)
        {
            return;
        }
        if (approvedToken != ChallengeToken)
        {
            throw new InvalidOperationException("The returned TXT token differs from the approved token. No validation record will be published.");
        }
        var certificate = await _reader.GetCertificateAsync(CertificateId, cancellationToken);
        VerifyCertificate(certificate);
        if (certificate?.State == "Succeeded")
        {
            ChallengeToken = string.Empty;
            NeedsDnsWrite = false;
            return;
        }
        if (certificate?.Token != ChallengeToken)
        {
            throw new InvalidOperationException("The TXT challenge changed while awaiting approval. Inspect it and obtain approval again.");
        }
        if (await InspectChallengeOwnerAsync(ChallengeToken, cancellationToken))
        {
            ChallengeTokenToPublish = ChallengeToken;
        }
    }

    internal async Task VerifyIssuedAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.ChallengeTimeout);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var certificate = await _reader.GetCertificateAsync(CertificateId, deadline.Token);
                VerifyCertificate(certificate);
                if (certificate?.State == "Succeeded")
                {
                    break;
                }
                await Task.Delay(_pollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Certificate {CertificateId} has not reached Succeeded. Inspect outstanding Azure operations before retrying.");
        }
        if (ChallengeToken.Length > 0)
        {
            var txt = await _reader.GetTxtAsync(TxtId, cancellationToken);
            if (txt is null || txt.TimeToLive != ChallengeTtl || txt.Values.Count != 1 || txt.Values[0] != ChallengeToken)
            {
                throw new InvalidOperationException("The validation TXT values or TTL differ from the prepared declaration.");
            }
        }
    }

    private async Task<bool> InspectChallengeOwnerAsync(string? token, CancellationToken cancellationToken)
    {
        if (await _reader.HasCnameAsync(CnameId, cancellationToken))
        {
            throw new InvalidOperationException("The validation owner has a CNAME. No existing DNS record will be replaced.");
        }
        var txt = await _reader.GetTxtAsync(TxtId, cancellationToken);
        if (txt is null)
        {
            ChallengeTtl = 300;
            return true;
        }
        if (string.IsNullOrWhiteSpace(token) || txt.Values.Count != 1 || txt.Values[0] != token)
        {
            throw new InvalidOperationException("The validation owner already has unrelated TXT data. No values or TTLs will be replaced.");
        }
        ChallengeTtl = txt.TimeToLive;
        return false;
    }

    private void VerifyCertificate(PreparationCertificate? certificate)
    {
        if (certificate is null)
        {
            return;
        }
        var subject = certificate.SubjectName.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)
            ? certificate.SubjectName[3..] : certificate.SubjectName;
        if (!string.Equals(subject, Hostname, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The managed certificate subject differs from the selected hostname.");
        }
        if (certificate.State is not ("Succeeded" or "Pending") ||
            certificate.State == "Pending" && !string.Equals(certificate.ValidationMethod, "TXT", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"The managed certificate is not an issued certificate or a pending TXT request (state: {certificate.State}). Failed or unknown requests are never overwritten.");
        }
    }
}
