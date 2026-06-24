# Setup Guide — local development

Get the iModel Data Import Service building and running on a workstation, against a real iModel,
without the Job Framework. For the production path see [`DEPLOYMENT.md`](DEPLOYMENT.md); for every
config knob see [`CONFIGURATION.md`](CONFIGURATION.md).

---

## 1. Prerequisites

| Need | Why |
|------|-----|
| **Node.js 20+** and npm | Runs the agent / CLI / HTTP service (iTwin.js 4.x native addons). |
| **.NET 8 SDK** | Builds and runs the Job Framework *client* (`import-job`). |
| iTwin Platform **QA/DEV** access | The service client must be able to read the target iModel. |
| Service client credentials | `CLIENT_ID` / `CLIENT_SECRET` for the client-credentials flow (same client the .NET app uses, e.g. `imodel-scanner-console-app`). |
| Network access to Core DB *(client only)* | The .NET client reads the mapping to build the JobSpec. The Node agent needs **no** DB access. |

---

## 2. Configuration for local dev

The agent's configuration is **self-contained** — it does **not** read the .NET app's settings.
It has its own `appsettings.json` (committed template) and `appsettings.Development.json` (your
real credentials, git-ignored) right beside `package.json`. `src/config.ts` reads them from this
folder when no environment variables are present.

The file holds **credentials/endpoints only**. iTwin / iModel / changeset ids are **not** stored
here — they always arrive from the Job Framework client (the JobSpec), or from `ITWIN_ID` /
`IMODEL_ID` / `CHANGESET_ID` env vars when running the local CLI / HTTP service.

`itwinjs-geometry-extractor/appsettings.Development.json` should contain:

```jsonc
{
  "Environments": {
    "qa": {
      "Authority":   "https://qa-ims.bentley.com",
      "ApiBaseUrl":  "https://qa-api.bentley.com",
      "ClientId":    "<your-client-id>",
      "ClientSecret":"<your-client-secret>",
      "Scopes":      [ "itwin-platform", "imodels:read" ]
    }
  }
}
```

Any of these can be overridden per-run with an environment variable (env vars always win) — see
[`CONFIGURATION.md`](CONFIGURATION.md).

---

## 3. Build

```powershell
# Node agent / CLI / service
cd itwinjs-geometry-extractor
npm install
npm run build          # tsc → lib/

# .NET client (from repo root)
cd ..
dotnet build iModelImportConsole.csproj
```

---

## 4. Run the console app's HTTP host (recommended)

You don't run the agent by hand. The **.NET console app hosts one HTTP server** (the `serve`
command) that does everything from a single process:

| Route | Purpose |
|-------|---------|
| `POST /import` | Builds the JobSpec from Core DB and **triggers a Job Framework job** (via `JobFrameworkClient`) that runs the agent. |
| `GET /import/{jobId}` | Job status. |
| `POST /staging/batches` | The temporary **DImES stand-in** — receives the agent's batches and stages them to the Staging DB (same logic as production `STEP 5`). |
| `GET /health` | Liveness. |

```powershell
# from the repo root, in its own terminal — leave it running:
dotnet run -- serve                            # listens on http://localhost:5080/
# or pick a different address:
dotnet run -- serve --url http://localhost:6000/ --env qa
```

Trigger an import with a single HTTP call — the console app creates the job, the framework runs
the agent, and the agent posts batches back to this same host:

```powershell
# point geometry, mapped classes containing "Deck":
$body = @{ class = "Deck"; geometryMode = "point" } | ConvertTo-Json
Invoke-RestMethod http://localhost:5080/import -Method Post -ContentType 'application/json' -Body $body

# preview only (returns the JobSpec, creates no job):
$body = @{ class = "Deck"; dryRun = $true } | ConvertTo-Json
Invoke-RestMethod http://localhost:5080/import -Method Post -ContentType 'application/json' -Body $body

# then poll status:
Invoke-RestMethod http://localhost:5080/import/imp-20260619-101500-ab12cd34
```

`POST /import` body (all fields optional; missing values fall back to `appsettings`):

| Field | Default | Notes |
|-------|---------|-------|
| `env` | the host's `--env` | `qa` \| `dev` \| `prod` |
| `class` | (all mapped) | substring filter on class name |
| `geometryMode` | `point` | `point` \| `2d-footprint` \| `none` |
| `pageSize` | `200` | elements per batch |
| `tol` | `0.01` | chord tolerance (2d-footprint) |
| `iTwinId` / `iModelId` / `changesetId` | `Defaults` | override the target |
| `dryRun` | `false` | return the JobSpec without creating a job |

> **Staging-only stand-in.** If you just want the DImES receiver (no import API), run
> `dotnet run -- dimes-stub` instead — it hosts only `GET /health` + `POST /staging/batches` on
> `http://localhost:5080/`.
>
> When the real DImES service is ready, point `JobFramework:DimesStagingUrl` at it and the agent
> posts there instead — nothing else changes.

---

## 5. Run the agent directly (optional / debugging)

Normally the **Job Framework** runs the agent for you (triggered by `POST /import`). For
debugging you can still run it standalone against the host's staging endpoint:

```powershell
cd itwinjs-geometry-extractor

# Point geometry (default), one class:
node lib/agent/imodel-import-agent.js --class Deck__x005C__Deck --dimes-url http://localhost:5080

# Footprint geometry, finer faceting, smaller pages:
node lib/agent/imodel-import-agent.js `
  --class Deck__x005C__Deck `
  --geometry-mode 2d-footprint --tol 0.005 --page-size 50 `
  --dimes-url http://localhost:5080
```

The agent prints progress to stderr and exits 0 on success. The host logs each batch it stages.

---

## 6. Drive it through the .NET CLI (alternative to the HTTP API)

The same import core is available as a CLI command — handy for scripts and dry-runs:

```powershell
# Preview only — reads Core DB, creates no job:
dotnet run -- import-job --dry-run

# Limit to mapped classes containing "Deck", footprint geometry, then watch:
dotnet run -- import-job --class Deck --geometry-mode 2d-footprint --watch
```

`--dry-run` prints the exact JobSpec the client would submit to the Job Framework — copy it into
a file and feed it to the agent via `JOB_SPEC_FILE` to mimic the production injection:

```powershell
$env:JOB_SPEC_FILE = "C:\temp\jobspec.json"
node itwinjs-geometry-extractor\lib\agent\imodel-import-agent.js
```

---

## 7. Optional: the geometry HTTP service

For ad-hoc geometry extraction (not part of the import path) you can run the always-warm
service from the [README](../README.md):

```powershell
npm run serve          # POST /geometry, /classes, GET /health on :3001
```

---

## Troubleshooting

| Symptom | Cause / fix |
|---------|-------------|
| `Missing configuration 'ClientId'` | No env var **and** no `appsettings`. Provide one (see step 2). |
| `401` from the iModels API | QA/DEV token sent to prod (or vice-versa). Check `ITWIN_ENV` / `API_BASE_URL` match the credentials. |
| `JobSpec.dimesStagingUrl is required` | Pass `--dimes-url` (local) or set `DIMES_STAGING_URL`. The agent refuses to run with nowhere to send data. |
| Cold open takes ~15 s | First checkpoint access streams blocks into `.cache/`; subsequent runs are warm and fast. |
| `2d-footprint` OOMs | Faceting is memory-hungry — lower `--page-size`, raise `--tol`, or use `point` mode. |
