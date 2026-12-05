# MattKotsenas

Personal website for [matt.kotsenas.com](https://matt.kotsenas.com). The site is generated using [Hugo](https://gohugo.io/) with the [Blowfish](https://blowfish.page/) theme.

## Building locally

```bash
# Generate the site with the production Docker build
docker build --target export --output type=local,dest=public -f build/Dockerfile .
```

## Development server

```bash
dotnet tool restore
dotnet aspire start

# Open http://localhost:1313
```

## Azure deployment

Pushes to `main` [publish the blog to Static Web Apps through Aspire](docs/configure-azure-deployment.md#publish-to-static-web-apps).
The [retirement checklist](docs/container-app-migration.md#app-service-retirement) tracks the old App Service host, which no longer receives updates.

The AppHost also defines [operator-only bootstrap](docs/configure-azure-deployment.md#run-bootstrap) for the main-only
GitHub OIDC identity. CI checks the generated Azure templates with `publish-and-diff`.

## Azure DNS

The homelab AppHost owns the DNS zones and their delegation. The blog operator owns the four public
routing records; publication does not write them. See the [routing handoff](docs/container-app-migration.md#routing-handoff) before changing traffic.

## Public HTTPS health

The **Public HTTPS Health** workflow defines daily TLS, certificate-lifetime, and HTTP checks for the public
website domains. Run the same checks locally on demand:

```bash
dotnet aspire do check-public-https --environment preview --non-interactive
```

## Creating a new post

```bash
# Create a new post (replace 'my-post-slug' with your post's URL slug)
docker run --rm -v "${PWD}:/src" "$(docker build --quiet --target dev -f build/Dockerfile .)" new posts/my-post-slug/index.md
```

This creates a new post with the correct frontmatter. To add a hero image:

1. Add an image named `feature.jpg` or `feature.png` to the post folder
2. The `showHero: true` frontmatter is already set by the archetype

## Credits

Cover photo credit [Taylor Bennett](https://www.flickr.com/photos/taylor90/14141304296).
