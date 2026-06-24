# Deployment Guide

How to package the iModel Data Import Service agent and run it under Kubernetes + the Job
Framework. All manifests live in [`../deploy/`](../deploy). For local-only runs see
[`SETUP.md`](SETUP.md); for the request flow see [`WORKFLOW.md`](WORKFLOW.md).

```
deploy/
  Dockerfile                         multi-stage agent image
  .dockerignore
  k8s/
    configmap.yaml                   non-secret config (ITWIN_ENV, endpoints, knobs)
    secret.example.yaml              template for CLIENT_SECRET, DIMES_TOKEN, …
    job.yaml                         one-Job-per-import template
    deployment.yaml                  optional always-on geometry HTTP service
  job-framework/
    agent-job-registration.yaml      registers the agent with the Job Framework
  pipelines/
    cd-range.yaml                    environment range (dev → qa → prod)
    cd-pipeline.yaml                 build + push + deploy pipeline
```

---

## 1. Build & push the image

The build context is the `itwinjs-geometry-extractor/` folder. The image is **fully
env-driven** — it bakes in no credentials and needs no `appsettings` file.

```powershell
cd itwinjs-geometry-extractor
docker build -f deploy/Dockerfile -t <registry>/imodel-data-import-service:<tag> .
docker push <registry>/imodel-data-import-service:<tag>
```

The Dockerfile is two-stage: a `node:20-bookworm` build stage (`npm ci` → `npm run build` →
`npm prune --omit=dev`) and a slim `node:20-bookworm-slim` runtime that runs as a non-root user
with `ITWIN_CACHE_DIR=/cache`. Its entrypoint is the agent:
`node lib/agent/imodel-import-agent.js`.

---

## 2. Configure the cluster

### Non-secret config — ConfigMap

`k8s/configmap.yaml` (`imodel-data-import-config`) holds the environment and endpoints:
`ITWIN_ENV`, `API_BASE_URL`, `AUTHORITY`, `DIMES_STAGING_URL`, `JOB_STATUS_URL`, and the default
`PAGE_SIZE` / `GEOMETRY_MODE` / `CHORD_TOL`. Edit per environment, then:

```powershell
kubectl apply -f deploy/k8s/configmap.yaml
```

### Secrets

Never commit real secrets. Create the Secret (`imodel-data-import-secrets`) from your secret
store (Azure Key Vault / sealed-secrets) or, for a sandbox:

```powershell
kubectl create secret generic imodel-data-import-secrets `
  --from-literal=CLIENT_ID=<client-id> `
  --from-literal=CLIENT_SECRET=<client-secret> `
  --from-literal=DIMES_TOKEN=<dimes-token> `
  --from-literal=JOB_STATUS_TOKEN=<status-token>
```

`secret.example.yaml` documents the shape — copy it to `secret.yaml`, fill it, and keep the
filled copy out of source control.

---

## 3. Register the agent with the Job Framework

`job-framework/agent-job-registration.yaml` tells the framework how to schedule the agent: its
image, entrypoint, the **JobSpec parameter contract** (delivered as a file via `JOB_SPEC_FILE`),
which ConfigMap/Secret to inject, the status callback paths, resource profile, concurrency
(`maxParallelJobs: 4`, `perITwinSerial: true`), and retry policy.

```powershell
kubectl apply -f deploy/job-framework/agent-job-registration.yaml
```

> Field names are platform-specific — adapt them to your Job Framework version. The *intent*
> (identify agent, image, invocation, JobSpec schema, resources, retry) is what matters and is
> modelled on the changed-elements `agent-job-registration.yaml` reference.

Once registered, the **normal** trigger is the .NET client:

```powershell
dotnet run -- import-job --geometry-mode point --watch
```

The framework starts the agent per job and injects the JobSpec the client built.

---

## 4. Run an import by hand (testing)

`k8s/job.yaml` documents the exact Job shape the framework produces and lets you run one
manually:

```powershell
# 1. Build the JobSpec with the client (reads Core DB):
dotnet run -- import-job --class Deck --dry-run > jobspec.json

# 2. Make it available to the pod as a ConfigMap (mounted at /etc/import/jobspec.json):
kubectl create configmap import-job-demo-spec --from-file=jobspec.json=jobspec.json

# 3. Apply the Job (substitute the id used above):
$env:JOB_ID = "demo"
(Get-Content deploy/k8s/job.yaml) -replace '\$\{JOB_ID\}', $env:JOB_ID | kubectl apply -f -
```

The Job mounts the spec read-only, pulls config from the ConfigMap + Secret, gives the agent an
`emptyDir` cache, and cleans itself up (`ttlSecondsAfterFinished: 3600`). `backoffLimit: 2`
covers whole-pod retries; per-batch retries live in the agent.

Inspect a run:

```powershell
kubectl get jobs -l app=imodel-data-import-service
kubectl logs -l job-id=demo --tail=200
```

---

## 5. Local testing WITHOUT a Job Framework (recommended for dev)

You do **not** need a real Job Framework to test the agent end to end. The framework's only job
is to *run the agent container and inject env vars* — so you simulate it by running the container
yourself with an `.env` file. This mirrors the changed-elements `test-docker-build.ps1` workflow.

> For the full three-level local guide (serve host + Level 1 fake batch, Level 2 on-host agent,
> Level 3 Docker) with every command and troubleshooting, see the repo-root
> [`TESTING.md`](../../TESTING.md). This section is the Docker (Level 3) summary.

> **Why not just point the .NET client at a Job Framework URL?** The framework does not expose a
> simple public `POST /jobs` that our client calls; it is Bentley's internal, environment-specific
> orchestration that *runs* registered agents. The `import-job` / `POST /import` →
> `JobFrameworkClient` path is the **production** trigger and needs that real (internal) framework
> endpoint. For local dev, simulate the framework with Docker as below.

```powershell
# 1. Prepare the agent's env (real secrets; git-ignored):
cd itwinjs-geometry-extractor
Copy-Item .env.template .env       # then edit: CLIENT_SECRET, ITWIN_ID, IMODEL_ID, JOB_CLASSES…
#    Keep DIMES_STAGING_URL=http://host.docker.internal:5080 so the container reaches the host.

# 2. Start the console app's staging host on the host machine (repo root, separate terminal):
dotnet run -- serve               # hosts POST /staging/batches (+ /import) on :5080

# 3. Build the image, verify it, and run the agent against the host — one script:
.\test-docker-build.ps1            # add -SkipExecution to only build + validate the image
```

`test-docker-build.ps1` builds the agent (`npm run build`), builds the Docker image, checks the
image contents (entrypoint, `node_modules`, the `@bentley/imodeljs-native` addon + CrashpadHandler),
and runs the container for ~15 s to confirm it initializes. The agent opens the read-only
checkpoint, processes the classes in `JOB_CLASSES`, and POSTs batches back to the `serve` host,
which stages them to the DB — a complete loop with no framework involved.

Manual equivalent of the run step:

```powershell
docker run --rm --env-file .env --add-host host.docker.internal:host-gateway imodel-data-import-service:test
```

> **Networking gotcha.** Inside the container, `localhost` is the container — not your machine.
> Use `host.docker.internal` to reach a console app running on the host.

---

## 6. Optional — always-on geometry service

`k8s/deployment.yaml` runs `src/server.ts` (the warm geometry HTTP service on `:3001`) as a
long-lived Deployment for ad-hoc extraction. This is **not** part of the import path and is
optional. Apply it only if a caller needs synchronous geometry:

```powershell
kubectl apply -f deploy/k8s/deployment.yaml
```

---

## 7. CI/CD

`pipelines/cd-pipeline.yaml` builds the image, runs `npm run build`, pushes to the registry, and
deploys the manifests; `pipelines/cd-range.yaml` defines the environment promotion range
(dev → qa → prod). Both mirror the changed-elements pipeline pair. Wire them to your Azure
DevOps project and set the registry + cluster service-connection variables.

Typical stages:

1. **Build** — `npm ci` → `npm run build` → `docker build` → push tagged image.
2. **Deploy(dev)** — apply ConfigMap/Secret/agent-registration to the dev cluster.
3. **Promote(qa → prod)** — re-apply with the environment-specific ConfigMap, gated by approvals
   per `cd-range.yaml`.

---

## Pre-flight checklist

- [ ] Image built from `deploy/Dockerfile` and pushed to the registry.
- [ ] `imodel-data-import-config` ConfigMap applied for the target environment.
- [ ] `imodel-data-import-secrets` Secret created (CLIENT_SECRET, DIMES_TOKEN, …).
- [ ] Agent registered with the Job Framework (`agent-job-registration.yaml`).
- [ ] `DIMES_STAGING_URL` reachable from the cluster and accepts `POST /staging/batches`.
- [ ] Service client has read access to the target iModel in the right environment.
- [ ] `.NET` client `appsettings.json` `JobFramework` section points at the right URLs + `AgentId`.
- [ ] A `--dry-run` JobSpec looks correct before the first real run.
