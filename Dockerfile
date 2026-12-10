# syntax=docker/dockerfile:1

# Build stage: publishes the Web API and, alongside it, an EF Core migrations bundle. The bundle is
# built here because applying migrations needs the SDK and the dotnet-ef tool, neither of which the
# runtime image carries -- the bundle is a plain executable that the entrypoint can run before the
# API starts, so the deployed container never needs the SDK.
# The sdk and aspnet tags are pinned to the exact patch the floating 10.0 tag resolved to when they were
# pinned (the digests of 10.0 and of these tags matched on mcr.microsoft.com), so a rebuild gets the same
# toolchain and runtime until someone bumps them on purpose. global.json is not copied in: the SDK
# the image carries is the one it builds with.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
WORKDIR /source

# Restored first and on their own so the tool and package layers survive a source-only change.
COPY .config/dotnet-tools.json .config/
RUN dotnet tool restore

# Central package management: the project files name their packages and this file alone gives the
# versions, so restore fails outright without it. It belongs in this layer rather than with the
# sources below for the same reason the csproj files do — a source-only change must not invalidate
# the restore cache, and a version change should.
COPY Directory.Packages.props ./

# The shared build settings (target framework, nullable, warnings as errors) are imported by every
# project, so restore cannot evaluate a project without them: Directory.Build.shared.props at the root
# and the src/Directory.Build.props that imports it. Same layer rule as above.
COPY Directory.Build.shared.props ./
COPY src/Directory.Build.props src/

COPY src/Presentation/ArturRios.Heimdall.WebApi/ArturRios.Heimdall.WebApi.csproj src/Presentation/ArturRios.Heimdall.WebApi/
COPY src/Application/ArturRios.Heimdall.Command/ArturRios.Heimdall.Command.csproj src/Application/ArturRios.Heimdall.Command/
COPY src/Application/ArturRios.Heimdall.Query/ArturRios.Heimdall.Query.csproj src/Application/ArturRios.Heimdall.Query/
COPY src/Application/ArturRios.Heimdall.Shared/ArturRios.Heimdall.Shared.csproj src/Application/ArturRios.Heimdall.Shared/
COPY src/Domain/ArturRios.Heimdall.Domain/ArturRios.Heimdall.Domain.csproj src/Domain/ArturRios.Heimdall.Domain/
COPY src/Infrastructure/ArturRios.Heimdall.Data/ArturRios.Heimdall.Data.csproj src/Infrastructure/ArturRios.Heimdall.Data/
COPY src/Infrastructure/ArturRios.Heimdall.Billing.Paddle/ArturRios.Heimdall.Billing.Paddle.csproj src/Infrastructure/ArturRios.Heimdall.Billing.Paddle/
RUN dotnet restore src/Presentation/ArturRios.Heimdall.WebApi/ArturRios.Heimdall.WebApi.csproj

COPY src/ src/

RUN dotnet publish src/Presentation/ArturRios.Heimdall.WebApi/ArturRios.Heimdall.WebApi.csproj \
        --configuration Release --no-restore --output /app

# Framework-dependent on purpose: the runtime image already ships the .NET runtime the bundle needs,
# so there is no reason to duplicate it. DesignTimeDbContextFactory reads the connection string from
# HEIMDALL_DATA_CONNECTIONSTRING when the bundle runs, and the entrypoint sets it, for the bundle's
# process alone, to the migrations' connection string (docker/entrypoint.sh).
#
# The placeholder connection string is what DesignTimeDbContextFactory needs to hand `dotnet ef` a
# DbContext while the bundle is built; nothing connects here, and the bundle reads the real one from
# its environment when it runs.
RUN HEIMDALL_DATA_CONNECTIONSTRING="Host=localhost;Port=5432;Database=heimdall;Username=postgres;Password=postgres" \
    dotnet ef migrations bundle \
        --project src/Infrastructure/ArturRios.Heimdall.Data \
        --startup-project src/Infrastructure/ArturRios.Heimdall.Data \
        --configuration Release \
        --output /app/heimdall-migrate \
        --force

# Runtime stage.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7 AS final
WORKDIR /app

# curl is installed for the container health check alone: the runtime image ships neither curl nor
# wget, and without one Compose has no way to tell a started container from a ready one -- which is
# what "depends_on: service_healthy" needs to be meaningful for anything placed in front of the API.
RUN apt-get update \
    && apt-get install --yes --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app .
COPY docker/entrypoint.sh /usr/local/bin/entrypoint.sh
RUN chmod +x /usr/local/bin/entrypoint.sh /app/heimdall-migrate

# Serilog writes under this directory (HEIMDALL_LOG_DIRECTORY) and the seeder needs nothing writable,
# so the container can drop to the image's non-root user once the directory belongs to it.
ENV HEIMDALL_LOG_DIRECTORY=/app/logs
RUN mkdir -p /app/logs && chown -R $APP_UID:$APP_UID /app/logs
USER $APP_UID

# Two ports, two audiences, and the split is what keeps the metrics private.
#
# 8080 is the API: the aspnet image's own default, named here so the Compose port mapping has an
# explicit counterpart to point at. It stays first -- it is the port anything reading this list for
# "the" port should find.
#
# 9464 is the Prometheus scrape endpoint (HEIMDALL_METRICS_PORT). Kestrel serves the same pipeline
# on both ports; what differs is that /metrics is answered only when the connection arrived on this
# one -- on 8080 it falls through to the API, which has no such route. Prometheus reaches 9464
# directly, over the private Docker network it shares with the container. Compose never publishes it,
# so it has no route from the host's interfaces, and Traefik only ever forwards to 8080. The decision
# is made on the socket's local port rather than on the Host header because Traefik forwards the
# client's own Host header -- a value any caller can set to whatever would pass the check.
#
# EXPOSE publishes nothing by itself; it documents the ports and is what Traefik's Docker provider
# reads. With two of them exposed, Traefik needs the service port stated explicitly
# (traefik.http.services.<name>.loadbalancer.server.port=8080) rather than guessed.
#
# Setting HEIMDALL_METRICS_PORT to another value moves the endpoint, and this list has to follow it,
# or Kestrel never listens where the endpoint is waiting.
ENV ASPNETCORE_HTTP_PORTS=8080;9464
EXPOSE 8080 9464

ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
CMD ["dotnet", "ArturRios.Heimdall.WebApi.dll"]
