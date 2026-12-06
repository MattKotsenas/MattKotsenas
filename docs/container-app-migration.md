# Hosting migration checklist

Static Web Apps serves all four public blog hostnames. Aspire publishes the site on pushes to
`main`. [Issue #22](https://github.com/MattKotsenas/MattKotsenas/issues/22) tracks App Service retirement.

## App Service retirement

The repository no longer publishes to App Service or declares its verification TXT records and Reader grant.
Merging this change stops refreshing the rollback site; it does not delete anything in Azure. Before removing
live resources, verify the first Static Web Apps-only publication from `main`, check the four public names
and historical URLs, and confirm no old deployment is running. Do not rerun older workflows or deploy older
templates: they can republish stale content or write obsolete hosting or DNS configuration.

Removing the app ends immediate App Service rollback and requires separate approval for the exact live
resources and GitHub settings. This repository change leaves every live DNS record untouched, including
the App Service verification TXT records. If those values are approved for removal later, preserve
unrelated values and TTLs. Incremental Azure deployments do not delete omitted grants.
Bootstrap no longer declares the old DNS grants or the `blog` RBAC Administrator grant.
Removing the four live assignments requires a separate approval and a publication check;
keep Contributor on `blog` for the deployment identity.

## Routing handoff

The homelab AppHost owns the DNS zones and their delegation. The blog operator owns the two apex
A records and two WWW CNAME records in Azure DNS. [Publishing to Static Web Apps](configure-azure-deployment.md#publish-to-static-web-apps)
does not change them. Any routing change requires separate approval. Preserve
delegation, Static Web Apps validation TXT records, and TTLs.

Keep verifying the public HTTPS schedule with the unchanged 30-day threshold. Initial certificate
issuance does not establish that Static Web Apps will serve a replacement before that guard trips.
