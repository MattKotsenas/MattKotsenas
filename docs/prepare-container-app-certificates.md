# Prepare Container Apps managed certificates

Run `dotnet aspire do prepare-certificates` for one approved hostname at a time. The AppHost declares
a managed certificate and a validation TXT record in separate Azure infrastructure modules. Aspire starts
the certificate module alongside a read-only challenge reader, then provisions DNS after exact-token approval.
This avoids waiting for issuance before publishing the record needed for issuance.

The command does not bind certificates, change application ingress, change traffic records, or delete resources.
Routine deployment, bootstrap, and public-health checks exclude both preparation modules. The exported
`generated/azure` tree includes them, so review the full export before applying templates outside Aspire.

## Service behavior and approval

The approved apex pilot issued `managed-kotsenas-com-txt` for `kotsenas.com` using a TXT record at `@` in the
`kotsenas.com` zone while public traffic remained on App Service.

The [ARM managed-certificate API](https://learn.microsoft.com/en-us/rest/api/resource-manager/containerapps/managed-certificates/create-or-update?view=rest-resource-manager-containerapps-2025-07-01)
and the pinned Azure provisioning SDK support TXT validation and a returned validation token.
The [managed certificate guide](https://learn.microsoft.com/azure/container-apps/custom-domains-managed-certificates)
documents public reachability and traffic-DNS requirements. The pilot establishes initial apex issuance,
not renewal eligibility or certificate coverage for the other hostnames.

A token does not identify its TXT owner. The apex pilot's verified owner is `@`; do not assume that layout
works for the other names. In particular, a TXT record cannot coexist with a CNAME at the same owner.
Confirm the record name and zone for each hostname before configuring `ValidationRecordName`; the
implementation deliberately supplies no default owner.

Approval to merge this source does not authorize execution. Approve the exact certificate request before
starting the command. When a new TXT record is needed, Aspire presents its resource ID, TTL, and exact value
for a separate confirmation before publishing it. An unattended run requires the exact previously approved
`CertificatePreparation:ApprovedValidationRecordId`, `ApprovedValidationTtl` (300), and
`ApprovedValidationToken`. Changing the record ID, TTL, or returned token stops publication. Binding,
DNS ownership transfer, traffic cutover, and cleanup require separate decisions.

## Prerequisites and resource names

Authenticate Azure CLI with an identity authorized to deploy in `blog` and the DNS scopes described in
[deployment authority](configure-azure-deployment.md#authority-and-prerequisites). No GitHub configuration,
new identity, or additional role assignment is part of preparation.

Live approval must also cover Aspire's infrastructure bookkeeping: Template Specs, deployments/state, and
hosting resource-group context setup. In pinned Aspire 17, context setup can fall back to a resource-group
CreateOrUpdate with an `aspire=true` tag when its group GET fails, even after preflight found the application.
`Azure:AllowResourceGroupCreation=false` does not disable that publish-mode path. The command therefore can
attempt a hosting-group metadata write in addition to the declared certificate/TXT writes. If this fallback
is outside the approved scope, stop before execution and resolve the deployment-context boundary with the owner.

The deployed `blog` Container App must already declare the hostname. Preparation reads its environment ID
and checks that the environment belongs to the configured subscription and `blog` resource group.
`Azure:Location` must match that environment. The DNS zones must already exist in the configured
`dnsResourceGroupName` resource group.

| Hostname | Managed certificate name | Validation zone |
| --- | --- | --- |
| `kotsenas.com` | `managed-kotsenas-com-txt` | `kotsenas.com` |
| `www.kotsenas.com` | `managed-www-kotsenas-com-txt` | `kotsenas.com` |
| `matt.kotsenas.com` | `managed-matt-kotsenas-com-txt` | `matt.kotsenas.com` |
| `www.matt.kotsenas.com` | `managed-www-matt-kotsenas-com` | `matt.kotsenas.com` |

The last name preserves the existing HTTP-validated certificate's resource identity. A matching certificate
in `Succeeded` is reused without a certificate or TXT PUT. This resource state alone does not establish its
current TLS validity or renewal eligibility.

Coordinate exclusive use of the exact certificate and validation-record names with every authorized writer.
Hold that coordination through the command and its readback. Confirm it for this run with
`CertificatePreparation:ExclusiveNamesConfirmed=true`. The flag records an operator assertion; it does not
acquire an Azure lock. ARM uses CreateOrUpdate. Absence checks cannot provide atomic create-only behavior,
and RBAC remains the authority boundary.

## Run an approved preparation

From the repository root, restore the pinned tools. Set `SUBSCRIPTION_ID` to the approved subscription GUID,
`HOSTNAME` to one table entry, and `VALIDATION_RECORD_NAME` to the confirmed owner relative to its validation
zone. Supply the owner exactly as confirmed; these instructions intentionally contain no executable guess.

```bash
dotnet tool restore
dotnet aspire do prepare-certificates \
  --environment preview \
  -- \
  --Azure:SubscriptionId="$SUBSCRIPTION_ID" \
  --Azure:Location=westus3 \
  --CertificatePreparation:Hostname="$HOSTNAME" \
  --CertificatePreparation:ValidationRecordName="$VALIDATION_RECORD_NAME" \
  --CertificatePreparation:ExclusiveNamesConfirmed=true
```

The usual AppHost configuration providers also accept these keys. The optional `Azure:TenantId` selects
the Azure CLI tenant. If the approved existing DNS group differs from `dns`, pass
`--Parameters:dnsResourceGroupName=approved-dns-group` after the command's `--` separator for this run.
This parameter is shared with routine DNS deployment and bootstrap's DNS grants. Persisting an override
changes those targets' scopes too; do not store a preparation-only override in shared configuration.
Configuration is validated only when preparation is selected, before Aspire's Azure
authentication/context setup. A request needing DNS publication also requires available interaction or an
exact approved record ID, TTL, and token before provisioning. Direct invocation of detached preparation steps is rejected.

Preflight reads the deployed application, environment, exact certificate, and challenge owner. It rejects
a different certificate subject, failed/unknown certificate states, pending validation methods other than TXT,
a CNAME at the challenge owner, and unrelated TXT data. A second certificate/DNS check precedes provisioning.

A missing certificate is declared for creation. A pending TXT request is resumed through reads without
another certificate PUT. An existing exact challenge is left untouched, including its TTL. A new challenge
record contains only the returned token with TTL 300. Unrelated DNS records remain outside this module.
The preparation module owns this challenge record; the normal zone declarations omit it and incremental
deployment retains it.

Approve the displayed TXT only after verifying its owner, value, and scope against the separate DNS approval.
Declining leaves DNS untouched; the certificate request may remain active. The command rereads the certificate
and DNS owner after approval and stops if the token or unrelated DNS data changed. For an unattended rerun,
supply all three approved settings and add `--non-interactive`; general confirmation switches do not approve DNS.
The record ID must identify the exact TXT resource in the approved subscription, group, zone, and owner.
A token-only approval is rejected before provisioning.

The success summary identifies the certificate resource and any retained challenge owner/TTL. It requires
the certificate's ARM state to be `Succeeded` and checks any prepared TXT value and TTL. Tokens are public
DNS validation data and can appear in deployment parameters and state. Do not place credentials or private
keys in these settings.

## Failures, cancellation, and reruns

Azure and DNS provisioning are asynchronous and nontransactional. A failure can leave a certificate request,
a TXT record, Template Specs, and deployment state. The command performs no automatic cleanup or replacement
of failed certificates.

The challenge reader waits up to five minutes; configure `CertificatePreparation:ChallengeTimeout` with a
positive timespan up to `00:30:00`. The deadline applies to the reader. The approval prompt and concurrent
Azure deployment can remain pending longer. Issuance readback has its own wait with the same timeout, which
allows a resumed request to finish after DNS publication without another certificate PUT. A failed reader
does not cancel an in-flight provisioning step, so Aspire can still be waiting for that step. Ctrl+C cancels
the local pipeline; Aspire may attempt to cancel its ARM deployment. Neither cancellation nor a client timeout
proves the certificate provider stopped processing or cannot issue later.

Inspect the exact certificate, DNS record, and outstanding deployment before retrying. Report any state that
cannot be read as unknown. Re-establish exclusive name coordination. A matching pending TXT request can resume;
a matching issued certificate requires no new token. Changed subjects, failed requests, unrelated DNS values,
or unexpected resources require investigation and a new approval where the intended mutation set changes.
Never delete a partial request or verification record merely to make a rerun pass.

## Bind and verify separately

Preparation and binding share the certificate-naming rule in `BlogDomains.ManagedCertificateName`.
`AppHost.cs` enables the apex binding by default using that shared identity. The other three certificate-name
parameters have empty defaults, so those bindings remain disabled. There is no copied certificate name in
`appsettings.json` and no dependency on running certificate preparation during ordinary deployment.

Keep each additional binding a separate rollout decision. Its approved default can reference the same
shared naming rule after its certificate is ready. The binding must remain declared after migration;
automatic renewal does not require changing the managed certificate's resource name.

The existing parameters remain supported as optional overrides under `Parameters`:
`rootCustomDomainCertificateName`, `rootWwwCustomDomainCertificateName`, `blogCustomDomainCertificateName`,
and `blogWwwCustomDomainCertificateName`. An absent override uses the AppHost default, an empty string disables
the binding, and a nonempty value explicitly selects a managed certificate in the same environment. No override
is needed for the current apex binding. Persist intentional overrides in checked-in configuration rather than
relying on portal edits or one-off shell settings, and review configuration-provider overrides before deploying.

Test a bound hostname directly without changing public DNS. For the current apex environment:

```bash
curl --noproxy '*' --fail-with-body \
  --resolve kotsenas.com:443:4.148.87.198 \
  https://kotsenas.com/
```

Do not disable certificate verification or follow redirects to App Service. Require the expected HTTP
response and site content from the Container Apps address. The apex pilot returned HTTP 200 with the same
homepage as the unchanged preview image.

Before traffic changes, verify all four hostnames against Container Apps using their public Host/SNI names
and certificate validation while public DNS still routes to App Service. Establish renewal eligibility and
certificate rollover checks separately. Public App Service health and a certificate resource's
`Succeeded` state do not supply that evidence.
