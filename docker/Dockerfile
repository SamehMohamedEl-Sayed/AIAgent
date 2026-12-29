# syntax=docker/dockerfile:1.7

# ---------------------------------------------------------------------------
# Build stage. Project files are copied first so the restore layer is cached
# and only re-runs when a dependency actually changes.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY src/AgentSystem.SharedKernel/*.csproj      src/AgentSystem.SharedKernel/
COPY src/AgentSystem.Domain/*.csproj            src/AgentSystem.Domain/
COPY src/AgentSystem.Application/*.csproj       src/AgentSystem.Application/
COPY src/AgentSystem.Infrastructure/*.csproj    src/AgentSystem.Infrastructure/
COPY src/AgentSystem.API/*.csproj               src/AgentSystem.API/

RUN dotnet restore src/AgentSystem.API/AgentSystem.API.csproj

COPY src/ src/

RUN dotnet publish src/AgentSystem.API/AgentSystem.API.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

# ---------------------------------------------------------------------------
# Runtime stage. Runs as a non-root user with a read-only-friendly layout;
# writable paths are mounted as volumes.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app

# ICU is required because the application does not run in invariant mode for
# culture-sensitive formatting in generated reports.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

# The .NET base image already ships a user named "app", so a distinct name is
# used. UID 10001 matches runAsUser in k8s/deployment.yaml.
RUN groupadd --gid 10001 agentsystem \
    && useradd --uid 10001 --gid agentsystem --shell /usr/sbin/nologin --create-home agentsystem

COPY --from=build --chown=agentsystem:agentsystem /app/publish .

RUN mkdir -p /app/storage /app/logs /app/data && chown -R agentsystem:agentsystem /app/storage /app/logs /app/data

USER agentsystem

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_gcServer=1 \
    Infrastructure__FileStorageRoot=/app/storage \
    AI__Offline__QueueConnectionString="Data Source=/app/data/offline-queue.db"

EXPOSE 8080

# The liveness endpoint deliberately checks no dependency, so the container is
# only restarted when the process itself is unresponsive.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl --fail --silent http://localhost:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "AgentSystem.API.dll"]
