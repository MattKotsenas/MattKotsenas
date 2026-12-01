# Container Apps migration checklist

Track temporary migration permissions and rollout gates here. The scoped deployment identity handoff,
fresh main-only preview deployment, and retirement of the superseded application identity are complete.
Public traffic remains on App Service. Preserve resource identities, records, values, TTLs, and the four public
hostnames until their specific migration step is approved. Certificate execution, binding, DNS ownership/traffic,
and legacy cleanup require separate rollout decisions. The public HTTPS schedule remains active.

| Item | Current state | Removal or completion gate |
| --- | --- | --- |
| Deployment bootstrap | Managed identity and GitHub variable handoff completed; a fresh main-only OIDC preview deployment succeeded | Preserve the scoped identity and immutable-main federation; changes to trust or authority require review |
| Old deployment identity and subscription-wide grants | Superseded application, federation, home service principal, and three direct grants retired after separate approval | Keep the independent recovery operator and the new managed identity |
| Custom ACR push grant | Scoped deployment push and runtime pull verified; obsolete old-principal AcrPush and `AZURE_DEPLOYMENT_PRINCIPAL_ID` removed | Preserve the new deployment authority and the runtime identity's exact-registry AcrPull grant |
| Existing preview ACR | `LegacyRegistryPermissions`; fresh scoped deployment pushed an image and the runtime identity pulled it successfully | Preserve the registry and separate runtime pull identity |
| DNS deployment authority | Bootstrap temporarily grants Template Spec Contributor in `dns` and DNS Zone Contributor on both existing zones | Transfer root website-record declarations to the shared DNS owner while preserving values; decide the steady-state child-zone/record boundary. Explicitly revoke each unused grant and remove its `MigrationPermissions.cs` declaration |
| Legacy Web App lookup | Application reads hostname/verification data; bootstrap grants Reader on the exact `mattkotsenas` site in `Default-Web-WestUS` | After certificate readiness and approved traffic cutover, remove the lookup and its callers/parameters/artifacts; separately revoke Reader when unused |
| Existing production DNS targets | Records target App Service during preview | Audit all eight modeled record sets and delegation, preserve TTLs/verification values through ownership handoff, prepare certificates, then separately approve and verify the traffic change |
| [Certificate preparation](prepare-container-app-certificates.md) | Apex `managed-kotsenas-com-txt` issued with TXT validation at `@` while public traffic remained on App Service; existing HTTP certificate preserved | Establish certificate coverage and validation owners for the remaining names; initial issuance does not establish renewal eligibility |
| Custom-domain bindings | AppHost defaults enable only `kotsenas.com` using the certificate identity shared with preparation; direct Container Apps HTTPS passed with a trusted certificate and the expected homepage. The other three bindings remain disabled | Approve and persist each remaining binding, then validate all four names against Container Apps before traffic changes; renewal and rollover need separate evidence |
| Legacy production deployment job | `deploy-legacy-web-app-until-container-cutover` continues serving production | After validated Container Apps cutover and an agreed rollback window, explicitly approve removal of the legacy job, publish-profile secret, and obsolete App Service resources |
| Public HTTPS schedule | Workflow remains active | Leave it active; fingerprint rollover requires separate verification |

## Verification at each handoff

- Source: Release build/tests, formatting, `publish-and-diff` against `generated/azure`, and compilation of every
  Bicep file. The drift check regenerates output before reporting differences; review changed files after failure.
- Identity: fresh main-only GitHub OIDC, expected client/tenant/subscription, and effective scoped permissions.
  Validate the new identity independently of the old principal. Role removal and propagation/recovery checks
  require explicit operator action.
- Hosting: image publish and runtime pull, preview HTTP health, and unchanged public App Service targets.
- Ownership/cutover: capture before/after DNS values and delegation, prove certificate readiness, obtain approval,
  and test all public names after the change. Decide rollback and legacy-service deletion separately.

Incremental deployment preserves omitted Azure grants. Retiring subscription-wide grants and temporary scoped
grants requires explicit inventory and separately approved removal. Keep the recovery operator through validation.

Bootstrap can leave Azure resources/grants, OIDC settings, and earlier variable writes in place after a failure.
Follow the [recovery guidance](configure-azure-deployment.md#reruns-and-failures) before retrying. Recreating the
managed identity changes its principal; preserve its identity and validate dependent assignments and repository
variables before retiring recovery access.
