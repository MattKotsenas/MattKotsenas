# Deploy the blog

## Publish to Static Web Apps

A push to `main` publishes the blog after the Hugo build and AppHost checks pass. To publish manually,
run **Build and Deploy** from `main` and choose `static-site`. The default choice, `none`, runs the
checks and build without publishing.

If publication fails, inspect what the live site serves before retrying. Start a new run from current
`main`; do not rerun old workflows or deploy old templates. They can publish stale content or restore
retired hosting and DNS settings. The current workflow queues uploads and checks that its commit
still matches `main` before it starts Aspire.

The workflow runs `dotnet aspire do publish-static-site` with the Hugo artifact. Aspire checks the
existing Standard Static Web App in `blog` and its four custom domains before retrieving the deployment key.
It passes the key to the pinned upload client in memory. GitHub does not store the key as a secret or output.
Publication changes site content and routing rules; it does not provision Azure resources or edit DNS.

After upload, Aspire connects directly to Static Web Apps using the default hostname and all four
custom names. It checks the served artifact over trusted HTTPS, requires at least 30 days of certificate
validity, and checks historical redirects and 404 responses. Sibling `.html` redirects can drop query
parameters; the root index redirect preserves them. A failed check does not undo the upload.

## DNS and public HTTPS

The homelab AppHost owns the DNS zones and delegation. The blog operator owns the two apex A records
and two WWW CNAME records. Preserve the four Static Web Apps validation TXT values and their TTLs.
Review DNS changes separately and check the authoritative records and all four public names afterward.

The daily **Public HTTPS Health** workflow connects through public DNS. It requires HTTP 200 for a
`HEAD /` request and at least 30 days of certificate validity on each hostname. To run it locally:

```bash
dotnet tool restore
dotnet aspire do check-public-https --environment preview --non-interactive
```

An initial certificate or a passing check shows what the site serves at that moment. Neither tells you
whether Static Web Apps will serve a replacement before the 30-day threshold.

App Service and Container Apps are retired, and their old validation values have been removed.
[Issue #22](https://github.com/MattKotsenas/MattKotsenas/issues/22) tracks the migration.
App Service is no longer a rollback option.

## Check generated templates

CI runs this command to check the Bicep files in `generated/azure`:

```bash
dotnet tool restore
dotnet aspire do publish-and-diff --output-path generated/azure --environment preview --non-interactive
```

The command regenerates the files, then fails if they differ. Review the diff even if the command fails.
For intentional changes, run `dotnet aspire publish --output-path generated/azure --environment preview --non-interactive`
and commit the reviewed output. These commands generate local files; they do not upload the site.

The `--environment preview` flag names the Aspire environment. It does not select a preview site:
`publish-static-site` always targets the existing production Static Web App.

## Run bootstrap

Use bootstrap to set up or repair the GitHub deployment identity. Routine publication does not run it.
Bootstrap targets the fixed identity `github-MattKotsenas-blog` in the `blog` resource group.
It does not create a second identity or recreate a missing Static Web App.

Get approval before running bootstrap. Sign in with Azure CLI and GitHub CLI as an operator who can
provision resources and assign roles in `blog`, create that resource group if needed, and change this
repository's Actions OIDC settings and variables. The GitHub identity itself needs Contributor on
`blog`; it needs no DNS access.

From the repository root, set `SUBSCRIPTION_ID` to the approved Azure subscription GUID and run:

```bash
dotnet tool restore
dotnet aspire do bootstrap \
  --environment preview \
  -- \
  --Azure:SubscriptionId="$SUBSCRIPTION_ID" \
  --Azure:Location=westus3
```

Bootstrap checks the Azure account and repository before provisioning. If the identity already exists,
bootstrap checks its federated credential and stops if it finds unexpected trust settings. After Azure
provisioning, it verifies the immutable GitHub OIDC subject for `main` and writes the repository variables
`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, and `AZURE_SUBSCRIPTION_ID`.
Changes to GitHub's OIDC subject format apply to the repository, so check any other workflows that use OIDC.

After bootstrap, use an approved publication from `main` to verify that the identity can deploy and the live
site serves the uploaded artifact. If bootstrap fails, check Azure resources and GitHub settings before
rerunning: some writes may already have succeeded. Keep the existing identity during repair. Replacing it
requires a separate handoff; the new principal needs its own assignment and a publication check before you
remove the old identity or its grants. Removing a grant from Bicep does not revoke it in Azure.
