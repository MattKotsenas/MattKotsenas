# Hosting migration checklist

Static Web Apps serves all four public blog hostnames. Aspire publishes the site on pushes to
`main`; the App Service push job keeps the rollback site current. [Issue #22](https://github.com/MattKotsenas/MattKotsenas/issues/22)
tracks what to retain until App Service retirement is separately approved.

## Container Apps preview retirement

The current AppHost no longer publishes a container image or provisions Container Apps resources
or certificates. Removing these declarations does not delete deployed resources.

Before teardown, verify that the normal `main` deployment still publishes to Static Web Apps,
that App Service still deploys, and that no old preview run is queued or running. Wait until
old preview runs are no longer eligible for rerun or verify they no longer have write access;
otherwise explicitly accept that risk before authorizing teardown. Do not rerun an older preview
workflow or deploy an older Aspire template: it can recreate the preview or restore old routing
records. An older certificate-preparation target can also reach live DNS.

Before approving teardown, review the exact resource inventory and verify the registry, Log
Analytics workspace, and runtime identity have no other consumers. Preserve the `blog` resource group, the live Static
Web App, the GitHub deployment identity, and all DNS records. In particular, the apex TXT record
that held the preview certificate challenge also contains Static Web Apps validation data.

## Routing handoff

The homelab AppHost owns the DNS zones and their delegation. The blog operator owns the two apex
A records and two WWW CNAME records in Azure DNS. [Publishing to Static Web Apps](configure-azure-deployment.md#publish-to-static-web-apps)
does not change them. A rollback or later routing change requires separate approval. Preserve
delegation, validation TXT records, and TTLs.

The blog AppHost manages the App Service verification TXT records. Bootstrap still declares
Template Spec Contributor in `dns`, DNS Zone Contributor on both zones, and Reader on the exact
App Service app. Inventory unused grants and explicitly revoke them when retiring the associated
templates. Incremental deployments do not delete omitted grants.

Keep verifying the public HTTPS schedule with the unchanged 30-day threshold. Initial certificate
issuance does not establish that Static Web Apps will serve a replacement before that guard trips.
