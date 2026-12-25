# syntax=docker/dockerfile:1
# Multi-stage build for PrintFarmer React + ASP.NET Core

ARG BUILD_VERSION=development
ARG VCS_REF=unknown
ARG GIT_SHA=unknown
ARG SOURCE_REPOSITORY=""
ARG SOURCE_ARCHIVE_URL=""
ARG SBOM_URL=""
ARG SDK_TAG

# Stage 1: Build React application
FROM node:24-alpine AS react-build
ARG GIT_SHA
ENV VITE_GIT_SHA=${GIT_SHA}
WORKDIR /app

# Copy package files (and .npmrc, which sets legacy-peer-deps) first for better caching
COPY src/Web/ReactApp/package*.json src/Web/ReactApp/.npmrc ./
RUN npm install --silent

# Copy React source code
COPY src/Web/ReactApp/ ./

# Build React application for production
RUN npm run build

# Stage 2a: Restore manifest - project files and MSBuild props/targets only.
# Pruning by filename keeps every transitively referenced project and the
# Directory.Build.* files that define package versions, so restore never runs
# against a partial project graph (same pattern as Dockerfile.multistage).
FROM mcr.microsoft.com/dotnet/sdk:${SDK_TAG} AS restore-manifest
WORKDIR /manifest
COPY src/ ./src/
RUN find ./src -type f \
      ! -name '*.csproj' \
      ! -name '*.sln' \
      ! -name 'Directory.Build.props' \
      ! -name 'Directory.Build.targets' \
      ! -name 'Directory.Packages.props' \
      -delete

# Stage 2b: Build .NET API
FROM mcr.microsoft.com/dotnet/sdk:${SDK_TAG} AS dotnet-build
ARG GIT_SHA
WORKDIR /

# Root files keep the repository layout: src/Directory.Build.props imports the
# root props (shared package versions), which reads VERSION and finds
# sixlabors.lic next to itself; ../../proto from /src/api resolves to /proto.
COPY Directory.Build.props ./
COPY sixlabors.lic ./
COPY global.json ./
COPY VERSION ./
COPY proto ./proto
COPY --from=restore-manifest /manifest/src/ ./src/

WORKDIR /src

# Restore dependencies
RUN dotnet --version && dotnet restore ./api/Farm.Web.Api.csproj

# Copy source code (absolute destination overwrites the pruned manifest tree)
COPY src/ /src/

# Publish the API
RUN dotnet publish ./api/Farm.Web.Api.csproj \
    -c Release \
    -o /app/publish \
    -p:GitCommitSha=${GIT_SHA} \
    --no-restore \
    --verbosity minimal

# Stage 3: Final runtime image
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
ARG BUILD_VERSION
ARG VCS_REF
ARG SOURCE_REPOSITORY
ARG SOURCE_ARCHIVE_URL
ARG SBOM_URL
WORKDIR /app

LABEL org.opencontainers.image.title="PrintFarmer Monolith" \
      org.opencontainers.image.description="PrintFarmer API and web client monolith" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.source="${SOURCE_REPOSITORY}" \
      org.opencontainers.image.revision="${VCS_REF}" \
      org.opencontainers.image.version="${BUILD_VERSION}" \
      org.printfarmer.source-archive="${SOURCE_ARCHIVE_URL}" \
      org.printfarmer.sbom="${SBOM_URL}"

# Install curl for health checks
RUN apt-get update && \
    apt-get install -y curl && \
    rm -rf /var/lib/apt/lists/*

# Copy .NET application
COPY --from=dotnet-build /app/publish .

# Copy React build output to wwwroot
COPY --from=react-build /app/dist ./wwwroot
COPY LICENSE /usr/share/licenses/printfarmer/LICENSE
COPY THIRD-PARTY-NOTICES.md /usr/share/licenses/printfarmer/THIRD-PARTY-NOTICES.md

# Create directories for file storage
RUN mkdir -p /app/uploads /app/gcode /app/slicers /data

# Set environment variables
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
ENV ASPNETCORE_ENVIRONMENT=Production
ENV PFARM__SourceInfo__Version=${BUILD_VERSION}
ENV PFARM__SourceInfo__Revision=${VCS_REF}
ENV PFARM__SourceInfo__RepositoryUrl=${SOURCE_REPOSITORY}
ENV PFARM__SourceInfo__SourceArchiveUrl=${SOURCE_ARCHIVE_URL}
ENV PFARM__SourceInfo__SbomUrl=${SBOM_URL}

# Expose ports
EXPOSE 8080

# Health check
HEALTHCHECK --interval=30s --timeout=10s --start-period=60s --retries=3 \
    CMD curl -f http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "Farm.Web.Api.dll"]
