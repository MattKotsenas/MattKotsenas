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

## Deployment

Pushes to `main` publish the blog to Static Web Apps. See [Deploy the blog](docs/configure-azure-deployment.md)
to publish manually, check public HTTPS, or recover deployment access.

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
