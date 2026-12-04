FROM hugomods/hugo:0.145.0@sha256:879cf9ff9c411cf9a2904d466bedcac1f26a8c09fcdb663ca90dcf94a47f49cb AS hugo
WORKDIR /src

FROM hugo AS dev

FROM hugo AS build
COPY . .
RUN hugo --minify

FROM scratch AS export
COPY --from=build /src/public /
