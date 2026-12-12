# Build from src/rust (the workspace root):  docker build -f mwbplus-relay/Dockerfile -t mwbplus-relay-rs .
# Static musl binary on an empty base image; same port and settings as the C# image (env Relay__*, ASPNETCORE_URLS/HTTP_PORTS).
FROM rust:1-alpine AS build
RUN apk add --no-cache musl-dev
WORKDIR /src
COPY . .
RUN cargo build --release --locked -p mwbplus-relay

FROM scratch
COPY --from=build /src/target/release/mwbplus-relay /mwbplus-relay
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER 65534
ENTRYPOINT ["/mwbplus-relay"]
