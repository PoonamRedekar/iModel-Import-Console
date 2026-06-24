# Local Testing & Running Guide

How to run and test the **complete iModel data-import loop** on your own machine — no real
Job Framework required. Every command below has been verified end-to-end.

For the production deployment path (Kubernetes + Job Framework) see
[`imodel-data-import-agent/docs/DEPLOYMENT.md`](imodel-data-import-agent/docs/DEPLOYMENT.md).

---

## What you are testing

```
┌─ Terminal 1 ────────────────────────────────────────────────┐
│  dotnet run -- serve         (.NET console app, port 5080)   │
│    • POST /import            → triggers a Job Framework job   │
│    • POST /staging/batches   → DImES stand-in (writes to DB)  │
│    • GET  /health                                            │
└──────────────────────────────────────────────────────────────┘
                         ▲ POST /staging/batches
                         │
┌─ Terminal 2 ───────────┴──────────────────────────────────────┐
│  the agent: extracts elements + geometry from the real iModel  │
│  and POSTs batches to the serve host, which stages them.       │
└────────────────────────────────────────────────────────────────┘
```

The **serve host** (Terminal 1) plays two roles locally: the import API **and** the temporary
**DImES** stand-in (the only component that writes to the Staging DB). The **agent** (Terminal 2)
is an outbound, one-shot client — it reads the iModel and POSTs batches; it never writes to the DB
directly.

There are **three test levels**, smallest blast-radius first:

| Level | What it proves | Needs |
|-------|----------------|-------|
| **1** | mapping + DB write | serve host only (no iModel, no agent, no Docker) |
| **2** | real iModel → extract → stage | serve host + Node agent |
| **3** | the deployable container | serve host + Docker |

---

## One-time setup

### 1. Tooling

| Tool | Needed for | Check |
|------|-----------|-------|
| [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) | serve host (all levels) | `dotnet --version` |
| [Node 20](https://nodejs.org) | agent (Level 2) | `node --version` |
| [Docker Desktop](https://www.docker.com/products/docker-desktop) | container (Level 3) | `docker info` |

### 2. .NET credentials — `appsettings.Development.json`

In the repo root, create `appsettings.Development.json` (git-ignored) with your real
`Environments`, `Database` connection strings, and `Defaults` (iTwin/iModel/changeset ids). Use
`appsettings.json` as the template. The serve host and the `import-job` commands read this.

### 3. Agent build + credentials (Level 2/3)

```powershell
cd imodel-data-import-agent
npm install
npm run build                       # compiles src/ → lib/
Copy-Item .env.template .env        # then fill in CLIENT_SECRET, ITWIN_ID, IMODEL_ID, JOB_CLASSES…
```

`.env` is git-ignored. Keep `DIMES_STAGING_URL=http://host.docker.internal:5080` so the **container**
(Level 3) can reach the host; the **on-host agent** (Level 2) uses `--dimes-url http://localhost:5080`.

### 4. Allow Docker → host (Level 3, one-time, elevated)

Inside a container, `localhost` is the container — not your machine. The serve host therefore binds
the wildcard prefix `http://+:5080/` so it accepts the container's `Host: host.docker.internal`
header. That prefix needs a **one-time URL ACL**. Run once in an **elevated** PowerShell:

```powershell
netsh http add urlacl url=http://+:5080/ user=$env:USERDOMAIN\$env:USERNAME
```

> If you skip this, the serve host falls back to `localhost`-only (Levels 1 & 2 still work; the
> Docker container in Level 3 will get **HTTP 400 Invalid Hostname**).

---

## Terminal 1 — start the serve host (leave running)

```powershell
cd d:\iLNMDataImportExportRepo\iModel-Import-Console
dotnet run -- serve
```

Expected banner:

```
  Listening : http://+:5080/  (port 5080)
  Health    : GET  http://localhost:5080/health
  Import    : POST http://localhost:5080/import            (triggers a Job Framework job)
  Status    : GET  http://localhost:5080/import/{jobId}
  Batches   : POST http://localhost:5080/staging/batches   (agent → staging, same as STEP 5)
  Docker    : POST http://host.docker.internal:5080/staging/batches  (container → host)
```

Leave this window open. `Ctrl+C` stops it.

---

## Terminal 2 — run the tests

Open a **second** terminal for everything below.

### Health check

```powershell
Invoke-RestMethod http://localhost:5080/health
```

Expected: `status = ok`, `service = imodel-data-import-console`.

---

### Level 1 — fake batch (no iModel, no agent, no Docker)

Proves the mapping resolution + DB write in isolation. First list the **real mapped classes** for
your tenant (reads the Core DB; creates nothing):

```powershell
cd d:\iLNMDataImportExportRepo\iModel-Import-Console
dotnet run -- import-job --dry-run
```

Note the printed **iTwinId** and pick any listed class (e.g. `Deck__x005C__Deck`). Then POST a
hand-made batch:

```powershell
$batch = @{
  jobId       = "level1-test"
  iTwinId     = "<your-itwin-id>"        # the iTwinId printed by --dry-run
  iModelId    = "<your-imodel-id>"
  changesetId = ""
  className   = "Deck__x005C__Deck"      # any class from --dry-run
  page        = @{ index = 0; size = 1; isLast = $true }
  features    = @(
    @{
      elementId        = "0xLEVEL1TEST"
      classFullName    = "CivilDesignerProductsDynamic:Deck__x005C__Deck"
      userLabel        = "Fake-Deck-Level1"
      properties       = @{ Name = "Hello-Level1" }
      aspectProperties = @{}
      geometry         = @{ type = "POINT"; wkt = "POINT(153.08 -30.32)"; source = "point->origin" }
    }
  )
} | ConvertTo-Json -Depth 6

Invoke-RestMethod http://localhost:5080/staging/batches -Method Post -ContentType 'application/json' -Body $batch
```

Expected: `received = 1, staged = 1, geometriesStaged = 1, skipped = 0`.

> A **404 / `notFound`** means the `className` has no mapping for that iTwin — pick a class that
> appears in `--dry-run` output.

---

### Level 2 — Node agent on the host (real iModel, no Docker)

The everyday end-to-end test. Pulls the real read-only checkpoint, extracts elements + geometry,
and POSTs batches to the serve host.

```powershell
cd d:\iLNMDataImportExportRepo\iModel-Import-Console\imodel-data-import-agent
node lib/agent/imodel-import-agent.js --class Deck__x005C__Deck --dimes-url http://localhost:5080
```

Expected ending:

```
[agent]   page 1/1 → staged=12 geom=12 skipped=0
[status] succeeded — 12/12
[agent] DONE — 12/12 element(s) staged.
```

**Agent flags** (all optional; fall back to `.env` then config defaults):

| Flag | Meaning | Example |
|------|---------|---------|
| `--class` | comma-separated leaf class names | `--class Deck__x005C__Deck,Beam` |
| `--schema` | schema name | `--schema CivilDesignerProductsDynamic` |
| `--itwin` | iTwin GUID | `--itwin 28544a3a-…` |
| `--imodel` | iModel GUID | `--imodel d385b19f-…` |
| `--changeset` | changeset id (blank = latest) | `--changeset 904d7b9d…` |
| `--env` | `qa` \| `dev` \| `prod` | `--env qa` |
| `--geometry-mode` | `point` \| `2d-footprint` \| `none` | `--geometry-mode point` |
| `--page-size` | features per page | `--page-size 200` |
| `--tol` | chord tolerance | `--tol 0.01` |
| `--dimes-url` | where to POST batches | `--dimes-url http://localhost:5080` |
| `--job-id` | label for the run | `--job-id smoke-1` |

---

### Level 3 — Docker container (the deployable image)

**Build** (one-time, or after agent code changes). The image installs the private
`@bentley/imodeljs-native` package, so the build authenticates `npm ci` with your `.npmrc` passed
as a BuildKit **secret** (never baked into a layer):

```powershell
cd d:\iLNMDataImportExportRepo\iModel-Import-Console\imodel-data-import-agent
$env:DOCKER_BUILDKIT = 1
docker build -f deploy\Dockerfile --secret "id=npmrc,src=$HOME\.npmrc" -t imodel-data-import-agent:test .
```

**Run** the agent container against the host's serve host:

```powershell
cd d:\iLNMDataImportExportRepo\iModel-Import-Console\imodel-data-import-agent
docker rm -f imodel-import-agent 2>$null
docker run --name imodel-import-agent --add-host host.docker.internal:host-gateway --env-file .env imodel-data-import-agent:test
```

Expected ending: `[status] succeeded — 12/12`. In Docker Desktop the container shows as
**`imodel-import-agent` / Exited (0)** — the empty *PORTS* column is correct (the agent is an
outbound client; it does not listen).

> Inside `.env`, `DIMES_STAGING_URL` is `http://host.docker.internal:5080`. Change *what* is
> imported by editing `.env` (`JOB_CLASSES`, `GEOMETRY_MODE`, `PAGE_SIZE`, …).

**One-liner build + verify + run** via the helper script:

```powershell
cd d:\iLNMDataImportExportRepo\iModel-Import-Console\imodel-data-import-agent
.\test-docker-build.ps1            # add -SkipExecution to only build + validate the image
```

---

## serve-host command reference (Terminal 1)

| Command | Purpose |
|---------|---------|
| `dotnet run -- serve` | **Main**: import API + DImES stand-in on `:5080` |
| `dotnet run -- serve --url http://localhost:5080/` | Bind a specific prefix (localhost-only; no URL ACL needed) |
| `dotnet run -- import-job --dry-run` | Build the JobSpec from Core DB, list mapped classes (creates nothing) |
| `dotnet run -- import-job` | Build spec + create a Job Framework job (needs the real framework) |
| `dotnet run -- import-job-status --job-id <id>` | Poll a job's status |
| `dotnet run -- dimes-stub` | DImES stand-in **only** (`/health` + `/staging/batches`, no import API) |

---

## Troubleshooting

| Symptom | Cause | Fix |
|---------|-------|-----|
| `Db is busy: Profile … already in use` / `SQLite … database is locked` | A previous agent/host process still holds the iTwin.js workspace lock | Find and stop it: `Get-Process node,dotnet \| …`, then re-run. Only one process may open the checkpoint cache at a time. |
| Agent `AbortError: operation was aborted` on POST | A large batch took longer than the client timeout | Already fixed — the serve host bulk-writes a whole batch in one transaction. Ensure you're on the current build (`dotnet build`). |
| Container POST → **HTTP 400 Invalid Hostname** | serve host bound `localhost`-only; rejects the container's `Host: host.docker.internal` | Add the URL ACL (One-time setup §4), then restart `serve` so it binds `http://+:5080/`. |
| Container `EACCES: permission denied, mkdir '/app/.cache'` | Old image; cache dir not honoring `ITWIN_CACHE_DIR` | Rebuild the image — the agent now honors `ITWIN_CACHE_DIR=/cache`. |
| `npm error code E401` during `docker build` | `npm ci` couldn't auth to the private `@bentley` feed | Pass your `.npmrc` as a secret: `--secret "id=npmrc,src=$HOME\.npmrc"` (see Level 3 build). |
| Container `Cloud cache connect failed: … SSL CA cert` | Runtime image missing CA certificates | Rebuild — the runtime stage now installs `ca-certificates`. |
| serve host won't start: `Could not bind … Access is denied` | Wildcard prefix without a URL ACL | Add the URL ACL (§4) **or** run `dotnet run -- serve --url http://localhost:5080/` for localhost-only. |
| `import-job --dry-run` lists no classes | Core DB has no `data_segment` mappings for that iTwin, or wrong env | Confirm `appsettings.Development.json` `Database` + `Defaults.ITwinId`; try `--env qa`. |

---

## What local testing does **not** cover

The `POST /import` → `JobFrameworkClient` path is the **production** trigger. It calls Bentley's
internal, environment-specific Job Framework, which then runs the agent as a container and injects
the `JobSpec`. That framework is **not** locally callable — so locally you *simulate* it by running
the agent yourself (Level 2) or as a container (Level 3). Everything **after** the agent —
extraction, the batch contract, mapping resolution, and the DB writes — is exercised exactly as in
production.
