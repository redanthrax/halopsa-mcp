# Build stage
# Pin the SDK image so dotnet publish resolves reliably in CI. global.json requests
# 11.0.100 with rollForward=latestFeature, which this tag satisfies.
FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS builder

WORKDIR /app

# Copy project files (lockfile keeps Docker builds aligned with CI)
COPY HaloPsaMcp.csproj Directory.Build.props packages.lock.json ./

# Restore dependencies
RUN dotnet restore --locked-mode

# Copy source code
COPY . ./

# Build and publish the application
ARG VERSION=0.0.0-dev
RUN v="$VERSION"; case "$v" in [0-9]*.[0-9]*.[0-9]*) ;; *) v=0.0.0-dev ;; esac; \
    dotnet publish -c Release -o /app/publish --no-restore -p:Version="$v"

# Runtime stage — alpine cuts ~100 MB vs the default debian image.
# For .NET 11 Alpine, MCR publishes the rolling major.minor tag.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine@sha256:2ed709f1f77e0d3fd033bbf28d8b183ad636e0fe7aae11eb6a58c78b5d5ea11c AS runtime

# Apply Alpine security updates (base image may lag behind apk index).
RUN apk upgrade --no-cache && apk add --no-cache tzdata

# Non-root user (alpine has addgroup/adduser, not groupadd/useradd)
RUN addgroup -g 1001 -S dotnet && adduser -S -u 1001 -G dotnet dotnet

WORKDIR /app
COPY --from=builder /app/publish ./
COPY LICENSE NOTICE ./

# Token storage volume mount point
RUN mkdir -p /app/data && chown -R dotnet:dotnet /app/data

USER dotnet

# Default to JSON-formatted logs in containerized deployments. Override
# with LOG_FORMAT=text for human-readable console output during debugging.
ENV LOG_FORMAT=json

EXPOSE 3000
VOLUME ["/app/data"]

# Health is exposed on /health and /ready; rely on Kubernetes probes
# (helm chart configures liveness/readiness). No in-image HEALTHCHECK
# avoids shipping curl/wget and keeps the image attack surface minimal.

ENTRYPOINT ["dotnet", "HaloPsaMcp.dll", "--http"]
