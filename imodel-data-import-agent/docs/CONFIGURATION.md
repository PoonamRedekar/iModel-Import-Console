# Configuration Reference

Every knob for the iModel Data Import Service, where it comes from, and what it does. The agent
resolves configuration from **environment variables first**, then **this package's own**
`appsettings(.Development).json` (local-dev convenience, credentials only) — env vars always win.
The agent's settings are **separate** from the .NET console app's `appsettings.json`; there is no
shared file.

- **Credentials / endpoints** → `src/config.ts`
- **Per-job parameters** → the **JobSpec** (`src/agent/contracts.ts`), injected by the Job
  Framework or assembled from CLI flags / env vars for local runs (`src/agent/job-context.ts`)
- **.NET client** → `appsettings.json` (`JobFramework` section) + `import-job` CLI flags

---

## 1. Agent environment variables

### Credentials & host (config.ts)

| Variable | Required | appsettings fallback | Description |
|----------|----------|----------------------|-------------|
| `CLIENT_ID` | ✅ | `Environments.<env>.ClientId` | Service client id (client-credentials flow). |
| `CLIENT_SECRET` | ✅ (secret) | `Environments.<env>.ClientSecret` | Service client secret. |
| `AUTHORITY` | ✅ | `Environments.<env>.Authority` | IMS authority, e.g. `https://qa-ims.bentley.com`. |
| `API_BASE_URL` | ✅ | `Environments.<env>.ApiBaseUrl` | iTwin Platform API host, e.g. `https://qa-api.bentley.com`. Must match the token's environment. |
| `ITWIN_ENV` | — (default `qa`) | — | `qa` \| `dev` \| `prod`. Sets the `IMJS_URL_PREFIX` (`qa-`/`dev-`) before iTwin.js startup. |

### Target ids (from the JobSpec; env-only for local CLI/service)

These are **not** stored in the agent's settings file — the Job Framework client owns them and
delivers them in the JobSpec. The env vars below are only a convenience for the local CLI / HTTP
service.

| Variable | Source | Description |
|----------|--------|-------------|
| `ITWIN_ID` | JobSpec / env | Target iTwin GUID. |
| `IMODEL_ID` | JobSpec / env | Target iModel GUID. |
| `CHANGESET_ID` | JobSpec / env | Changeset; empty = latest (agent resolves). |

### Endpoints & processing knobs (job-context.ts / ConfigMap)

| Variable | Default | Description |
|----------|---------|-------------|
| `DIMES_STAGING_URL` | `http://localhost:5080` | Base URL of the DImES staging API — the agent's **only** data sink. |
| `DIMES_TOKEN` | — (secret) | Bearer token for DImES, if the staging API requires auth. |
| `JOB_STATUS_URL` | — | Base URL for Job Framework status callbacks. Omit to disable reporting. |
| `JOB_STATUS_TOKEN` | — (secret) | Bearer token for the status API. |
| `GEOMETRY_MODE` | `point` | `point` \| `2d-footprint` \| `none`. |
| `PAGE_SIZE` | `200` | Elements per batch posted to DImES. |
| `CHORD_TOL` | `0.01` | Chord tolerance (metres) for B-Rep faceting in `2d-footprint`. |

### Job delivery (Job Framework / k8s)

| Variable | Description |
|----------|-------------|
| `JOB_ID` | Correlation id for this run (also embedded in the JobSpec). |
| `JOB_SPEC_FILE` | Path to a JSON file containing the full JobSpec — **preferred** delivery (mounted by the framework / a ConfigMap). Read first. |
| `JOB_SPEC` | Full JobSpec as an inline JSON string (small specs). Used if `JOB_SPEC_FILE` is absent. |
| `JOB_CLASSES` | Comma-separated class names — the lite/local path when no JobSpec is supplied. |
| `JOB_SCHEMA` | Schema for `JOB_CLASSES` (optional; `""` = auto-resolve). |
| `ITWIN_CACHE_DIR` | Writable dir for streamed checkpoint blocks (set to `/cache` in the image). |

> **Precedence:** `JOB_SPEC_FILE` → `JOB_SPEC` → individual env vars + CLI flags → appsettings
> `Defaults`. So a bare `node lib/agent/imodel-import-agent.js --class Deck__x005C__Deck` works
> locally, while production always delivers a full JobSpec file.

---

## 2. The JobSpec

The contract between the .NET client and the Node agent (`src/agent/contracts.ts` ⇄
`Services/JobFramework/JobModels.cs`). The client builds it from the Core DB; the agent executes it.

| Field | Type | Description |
|-------|------|-------------|
| `jobId` | string | Correlation id. |
| `iTwinId` | string | Target iTwin GUID. |
| `iModelId` | string | Target iModel GUID. |
| `changesetId` | string | `""` = latest. |
| `environment` | string | `qa` \| `dev` \| `prod`. |
| `geometryMode` | enum | `point` \| `2d-footprint` \| `none`. |
| `pageSize` | int | Elements per DImES batch. |
| `chordTolerance` | number | Faceting tolerance (metres). |
| `dimesStagingUrl` | string | Where to POST batches. **Required.** |
| `jobStatusUrl` | string? | Where to POST progress/complete. Optional. |
| `classes` | `ClassSpec[]` | Classes to import. |

### `ClassSpec`

| Field | Type | Description |
|-------|------|-------------|
| `className` | string | Core DB leaf class name, e.g. `Deck__x005C__Deck`. |
| `schema` | string? | Schema name; `""` = auto-resolve. |
| `properties` | string[]? | **Flat** list of mapped source property names from Core DB. Empty = retrieve all. The agent splits these into element-level vs aspect-level using the iModel's own metadata. |
| `aspectClasses` | string[]? | Optional allow-list of fully-qualified aspect classes (`Schema:Class`). Empty = all. |

> **Why flat?** The element-vs-aspect split is *retrieval* logic and lives in the agent (migrated
> from the .NET STEP 1b). The client only knows *what is mapped* (from Core DB) — it does not open
> the iModel, so it cannot (and must not) decide which properties are aspects.

Example:

```json
{
  "jobId": "imp-2025-0042",
  "iTwinId": "1a2b…",
  "iModelId": "9f8e…",
  "changesetId": "",
  "environment": "qa",
  "geometryMode": "point",
  "pageSize": 200,
  "chordTolerance": 0.01,
  "dimesStagingUrl": "https://qa-dimes.bentley.com",
  "jobStatusUrl": "https://qa-jobs.bentley.com",
  "classes": [
    { "className": "Deck__x005C__Deck", "properties": ["Name", "Material", "Station"] }
  ]
}
```

---

## 3. .NET client — `appsettings.json`

The `JobFramework` section configures where the client submits jobs (CLI flags override these).

```jsonc
{
  "Defaults": {
    "GeometryMode": "point"            // default when --geometry-mode is omitted
  },
  "JobFramework": {
    "BaseUrl":         "https://qa-jobs.bentley.com",   // Job Framework API
    "DimesStagingUrl": "https://qa-dimes.bentley.com",  // baked into the JobSpec
    "JobStatusUrl":    "https://qa-jobs.bentley.com",   // status callbacks
    "AgentId":         "imodel-data-import-agent"        // registered agent to run
  }
}
```

### `import-job` CLI flags

| Flag | Default | Description |
|------|---------|-------------|
| `--env` | `qa` | Environment section in appsettings. |
| `--class <substr>` | (all) | Only mapped classes whose name contains this substring. |
| `--geometry-mode <m>` | `Defaults:GeometryMode` → `point` | `point` \| `2d-footprint`. |
| `--page-size <n>` | `200` | Elements per batch. |
| `--tol <m>` | `0.01` | Chord tolerance for faceting. |
| `--itwin / --imodel / --changeset` | `Defaults:*` | Override target ids. |
| `--job-framework-url <url>` | `JobFramework:BaseUrl` | Where to create the job. |
| `--dimes-url <url>` | `JobFramework:DimesStagingUrl` | Baked into the JobSpec. |
| `--status-url <url>` | `JobFramework:JobStatusUrl` | Baked into the JobSpec. |
| `--dry-run` | off | Print the JobSpec, create nothing. |
| `--watch` | off | Create the job, then poll until it reaches a terminal state. |

`import-job-status --job <jobId>` polls and prints a single job's current status.

---

## 4. Service endpoints (for reference)

| Caller | Method & path | Body |
|--------|---------------|------|
| Agent → DImES | `GET {dimesStagingUrl}/health` | — |
| Agent → DImES | `POST {dimesStagingUrl}/staging/batches` | `StagingBatch` |
| Agent → Job Framework | `POST {jobStatusUrl}/jobs/{jobId}/progress` | `JobProgress` |
| Agent → Job Framework | `POST {jobStatusUrl}/jobs/{jobId}/complete` | `JobProgress` |

See [`DIMES_STAGING_API.md`](DIMES_STAGING_API.md) for the full staging contract.
