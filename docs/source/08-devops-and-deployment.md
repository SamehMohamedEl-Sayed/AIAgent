# DevOps and Deployment

*Containers, Kubernetes, CI/CD, migrations and environment strategy.*

## Container image

`docker/Dockerfile` is a multi-stage build. Project files are copied before
source so the restore layer is cached and only re-runs when a dependency changes.

The runtime stage:

* runs as UID 10001, non-root, with `allowPrivilegeEscalation: false`;
* keeps a read-only-friendly layout — `/app/storage`, `/app/logs` and `/app/data`
  are the only writable paths, and all three are volumes;
* sets `DOTNET_gcServer=1` for throughput;
* defines a `HEALTHCHECK` against `/health/live`, deliberately not `/health/ready`
  — Docker restarts an unhealthy container, and a dependency outage is not a
  reason to restart a healthy process.

```bash
docker build -f docker/Dockerfile -t agentsystem-api:local .
docker run -p 8080:8080 -e ASPNETCORE_ENVIRONMENT=Development agentsystem-api:local
```

## Local stack

```bash
docker compose -f docker/docker-compose.yml up -d
docker compose -f docker/docker-compose.yml exec ollama ollama pull llama3.1
docker compose -f docker/docker-compose.yml exec ollama ollama pull nomic-embed-text
```

| Service | Port | Purpose |
| --- | --- | --- |
| api | 8080 | the application |
| sqlserver | 1433 | primary database |
| postgres (pgvector) | 5432 | vector store |
| redis | 6379 | distributed cache |
| rabbitmq | 5672 / 15672 | message bus and management UI |
| ollama | 11434 | local models |
| seq | 5341 | log viewer |
| otel-collector | 4317 / 4318 | traces and metrics |

Nothing except the database is required. The application degrades gracefully:
without Redis the cache is process-local, without RabbitMQ events stay in the
outbox, without Ollama the failover chain skips it.

The fastest path to a running system needs no containers at all — the
development profile uses SQLite and an in-memory vector store:

```bash
./scripts/development/setup.ps1
dotnet run --project src/AgentSystem.API
```

## Kubernetes

`k8s/` contains namespace, deployment, service, ingress, HPA, PDB, network policy
and configuration manifests.

### Probes

```yaml
livenessProbe:  { httpGet: { path: /health/live,  port: http }, periodSeconds: 15 }
readinessProbe: { httpGet: { path: /health/ready, port: http }, periodSeconds: 10 }
startupProbe:   { httpGet: { path: /health/live,  port: http }, periodSeconds: 5,
                  failureThreshold: 24 }
```

The startup probe allows two minutes for a cold start, and its existence is what
lets the liveness probe stay aggressive afterwards.

### Resources

CPU is requested but **not limited**. Throttling an async workload hurts tail
latency far more than it protects neighbours; memory is capped instead, because
memory exhaustion is the failure that actually threatens the node.

### Rollout safety

* `maxUnavailable: 0`, `maxSurge: 1` — capacity never dips during a rollout.
* `PodDisruptionBudget` with `minAvailable: 2` — voluntary disruptions cannot
  take the service below two pods.
* `topologySpreadConstraints` spread pods across nodes.
* HPA scales on CPU and memory, with a 300-second scale-down stabilisation window
  so bursty load does not cause flapping.

### Session affinity

The service sets `sessionAffinity: ClientIP` with a three-hour timeout. SignalR
hub connections are long-lived, and affinity keeps a client on the pod holding
its connection. Without a backplane this is required, not an optimisation.

### Network policy

Ingress is restricted to the ingress-nginx namespace. Egress allows DNS, the
in-namespace data stores and brokers, and outbound HTTPS to public addresses
only — RFC1918 ranges are excluded, so a compromised pod cannot scan the internal
network.

### Ingress

```yaml
nginx.ingress.kubernetes.io/proxy-body-size: "50m"      # matches the upload limit
nginx.ingress.kubernetes.io/proxy-buffering: "off"      # required for SSE streaming
nginx.ingress.kubernetes.io/proxy-read-timeout: "300"
```

Buffering must be off or streaming responses arrive all at once at the end,
defeating the purpose.

## Database migrations

Migrations are **not** applied by application pods in production. `Program.cs`
defaults `MigrateOnStartup` to the development environment only.

No migration is committed yet. Until the first one exists, development creates the
schema from the model with `EnsureCreated`. Create one before the first production
deployment:

```bash
./scripts/database/manage-migrations.ps1 -Action add -Name InitialCreate -Provider SqlServer
```

A database made by `EnsureCreated` has no migration history, so delete the local
database when you switch.

Preferred approach — a migration bundle, a self-contained executable that needs
neither the SDK nor the application on the deployment host:

```bash
./scripts/database/manage-migrations.ps1 -Action bundle
./artifacts/efbundle --connection "Server=...;Database=AgentSystem;..."
```

Alternatives:

```bash
# Idempotent SQL, applicable at any current migration level
./scripts/database/manage-migrations.ps1 -Action script

# Development only
./scripts/database/manage-migrations.ps1 -Action apply -Provider Sqlite
```

`DesignTimeDbContextFactory` reads the provider and connection string from
environment variables, so the same script targets SQL Server or SQLite.

In the cluster, migrations run as a `Job` (`k8s/migration-job.yaml`) that must
complete before pods roll. CI does not build its image, so set your own there. A rolling pod
therefore never talks to a schema it does not expect.

### Writing backwards-compatible migrations

During a rolling deployment both versions run simultaneously. Follow the
expand/contract pattern:

1. **Expand** — add the nullable column or new table; deploy code that writes
   both old and new.
2. **Migrate** — backfill.
3. **Contract** — deploy code that reads only the new shape; drop the old column
   in a later release.

Never combine a rename with a deployment: it is a drop plus an add, and the old
pods will fail.

## CI/CD

`.github/workflows/build.yaml` runs on every push and pull request:

| Job | Steps |
| --- | --- |
| build-and-test | restore, build, test with coverage, publish results and report |
| security-scan | `dotnet list package --vulnerable` (fails the build), deprecated check, CodeQL |
| container | buildx, push to GHCR, Trivy scan failing on HIGH/CRITICAL |

The vulnerable-package audit is the cheapest supply-chain control available and
is treated as a hard failure, not a warning.

`.github/workflows/deploy.yaml` is a template for staging and production:

* both are started by hand; add a protection rule to the `production` environment
  to require an approval;
* both run migrations to completion first, then roll;
* both smoke-test `/health/ready` and roll back on failure;
* production records the current revision beforehand so the rollback is exact;
* a concurrency group per environment prevents two deployments racing.

## Environment strategy

| Environment | Database | Vector store | Providers | Seeding |
| --- | --- | --- | --- | --- |
| Development | SQLite | In-memory | Ollama | on |
| Testing (CI) | In-memory | In-memory | none reachable | on |
| Staging | SQL Server | pgvector | hosted + local | off |
| Production | SQL Server | pgvector | hosted + local | off |
| DR | replica | replica | hosted + local | off |

Each environment gets isolated resources. Configuration is layered:
`appsettings.json` → `appsettings.{Environment}.json` → environment variables →
secret store. Environment variables use `__` for nesting:

```bash
AI__Providers__openai__ApiKey=sk-...
ConnectionStrings__Default=Server=...
```

## Customising deployment

### Adding an environment

1. Add `src/AgentSystem.API/appsettings.QA.json`.
2. Set `ASPNETCORE_ENVIRONMENT=QA`.
3. Add a matching job in `deploy.yaml` and a GitHub environment with its own
   secrets and protection rules.

Note that anything named other than `Development` gets production defaults:
Swagger off, HSTS on, migrations and seeding off.

### Changing the health-check strategy

Which checks gate readiness is decided by tags in `AddApiHealthChecks`. To stop a
provider outage from removing instances from the load balancer, drop the `ready`
tag from `ai-providers` — the offline queue already absorbs that failure mode.

### Running without Kubernetes

The image is a plain ASP.NET Core container. For Azure Container Apps or AWS ECS,
map the same environment variables and point the platform's health probe at
`/health/live` and its readiness gate at `/health/ready`. The persistent volume
is only needed if you keep the local file storage provider; with S3 or Azure Blob
the container becomes stateless apart from the offline queue's SQLite file, which
can live on an `emptyDir`.

### Tuning the autoscaler

The default targets 70 % CPU and 80 % memory across 3–20 replicas. Agent
workloads are I/O-bound while waiting on providers, so CPU may stay low while
latency rises; consider scaling on a custom metric instead:

```yaml
- type: Pods
  pods:
    metric: { name: agent_execution_duration_p95 }
    target: { type: AverageValue, averageValue: "5000" }
```
