# End-to-End Import Workflow

How a single import run flows from the .NET client, through the Job Framework, into the Node
agent, and out to the DImES staging API. See [`ARCHITECTURE.md`](ARCHITECTURE.md) for the
component model and [`CONFIGURATION.md`](CONFIGURATION.md) for every knob referenced here.

> **Golden rule:** the Node agent never touches a database. It reads the iModel checkpoint and
> POSTs processed batches to DImES, which is the only component that writes to the Staging DB.

---

## The nine steps

| # | Actor | Action |
|---|-------|--------|
| 1 | **User / scheduler** | Triggers the import — either `POST /import` on the console app's HTTP host (`dotnet run -- serve`) **or** the CLI `dotnet run -- import-job [--class …] [--geometry-mode …]`. Both call the same import core. |
| 2 | **.NET client** (`ImportJobRunner.CreateImportJobAsync`) | Reads the **Core DB mapping** — segments, mapped property names, geometry flags — for the target iTwin. This is the client's *only* data access. |
| 3 | **.NET client** | Builds a **`JobSpec`**: iTwin/iModel/changeset, environment, geometry mode, page size, DImES URL, and a flat `ClassSpec[]` (class name + mapped source property names). |
| 4 | **.NET client → Job Framework** (`JobFrameworkClient`) | Submits the job. `dryRun` stops here and returns the JobSpec; otherwise the framework accepts it and returns a `jobId`. |
| 5 | **Job Framework** | Schedules the registered agent (`agent-job-registration.yaml`), starts the container, and **injects the JobSpec** as a file (`JOB_SPEC_FILE`) plus credentials from ConfigMap/Secret. |
| 6 | **Node agent** (`imodel-import-agent.ts`) | Resolves the JobSpec (`job-context.ts`), authenticates with client credentials, and opens a **read-only V2 checkpoint** (`SnapshotDb.openCheckpoint`) — no briefcase, no write lease. |
| 7 | **Node agent** — per class | Resolves the schema, then **splits the flat property list into element-level vs aspect-level** using the iModel's own ECDbMeta (the migrated STEP 1b logic). Pages element IDs (`pageSize` at a time). |
| 8 | **Node agent** — per page | Retrieves element props, aspect props, and **geometry** (point origin or 2d-footprint), geolocates geometry to **WGS84 WKT**, assembles `FeatureRecord[]`, and **POSTs a `StagingBatch`** to `POST {dimesStagingUrl}/staging/batches`. Reports progress to the Job Framework. |
| 9 | **DImES Staging API** | Loads mapping config from Core DB, applies it to each raw feature, and **writes rows to the Staging DB**. Returns counts (`staged`, `geometriesStaged`, `skipped`). When the last page of the last class is acknowledged, the agent posts `complete` and exits 0. |

---

## Sequence diagram

```mermaid
sequenceDiagram
    autonumber
    actor User
    participant Net as .NET Client<br/>(ImportJobRunner)
    participant Core as Core DB
    participant JF as Job Framework
    participant Agent as Node Agent<br/>(imodel-import-agent)
    participant IM as iModel Checkpoint
    participant DImES as DImES Staging API
    participant Stg as Staging DB

    User->>Net: import-job --class … --geometry-mode …
    Net->>Core: read segments + mapped properties
    Core-->>Net: mapping rows
    Net->>Net: build JobSpec (ClassSpec[])
    alt --dry-run
        Net-->>User: print JobSpec, exit
    else create
        Net->>JF: create job (JobSpec)
        JF-->>Net: jobId
        JF->>Agent: start container + inject JobSpec
        Agent->>IM: openCheckpoint (read-only)
        loop each class
            Agent->>IM: resolve schema, split element/aspect props
            loop each page
                Agent->>IM: query element + aspect values + geometry
                Agent->>Agent: geolocate → WGS84 WKT
                Agent->>DImES: POST /staging/batches (StagingBatch)
                DImES->>Core: load mapping config
                DImES->>Stg: apply mapping + write rows
                DImES-->>Agent: { staged, geometriesStaged, skipped }
                Agent->>JF: POST /jobs/{id}/progress
            end
        end
        Agent->>JF: POST /jobs/{id}/complete (succeeded)
    end
    opt --watch
        Net->>JF: poll status until terminal
        JF-->>Net: succeeded / failed
        Net-->>User: summary
    end
```

---

## Geometry modes

The `geometryMode` in the JobSpec (`--geometry-mode` on the client) selects what the agent
produces per element. Geometry is always geolocated to **EPSG:4326** before it leaves the agent.

| Mode | What the agent does | WKT emitted |
|------|---------------------|-------------|
| `point` *(default)* | Reads the placement **origin**, transforms it through the iModel's ECEF location to lon/lat. Fast, cheap, no faceting. | `POINT(lon lat)` |
| `2d-footprint` | Runs `exportGraphics` to facet the real (B-Rep) solid, projects to a 2D footprint. CPU/memory heavy. | `LINESTRING` / `MULTILINESTRING` / `POLYGON` |
| `none` | Skips geometry entirely; stages properties only. | — |

---

## Failure & retry semantics

- **Per-batch** transient failures (DImES 5xx, network) are retried **inside the agent** with
  exponential backoff + jitter (`retry.ts`). Batches are **idempotent** per `(jobId, className, page)`,
  so a re-POST after a partial failure is safe.
- **Whole-pod** failures are retried by the Kubernetes Job (`backoffLimit`) and/or re-queued by
  the Job Framework (`retry.maxAttempts` in the agent registration).
- A class that yields **zero elements** is logged and skipped, not treated as an error.
- The agent exits **non-zero** only when a batch still fails after all retries, or the checkpoint
  cannot be opened — surfacing the failure to the Job Framework.

---

## Running it end to end locally

The console app hosts everything in one process — the import API **and** the temporary DImES
stand-in. See [`SETUP.md`](SETUP.md) for details.

```powershell
# 1. Start the console app's HTTP host (import API + DImES stand-in), leave it running:
dotnet run -- serve

# 2. Trigger an import with one HTTP call — the app creates the Job Framework job, the agent
#    runs, and its batches come back to /staging/batches on this same host:
$body = @{ class = "Deck"; geometryMode = "point" } | ConvertTo-Json
Invoke-RestMethod http://localhost:5080/import -Method Post -ContentType 'application/json' -Body $body

# 3. Poll status:
Invoke-RestMethod http://localhost:5080/import/<jobId>
```

> Prefer the CLI? `dotnet run -- import-job --class Deck --watch` uses the same import core.
> Want to run the agent by hand for debugging? See [`SETUP.md`](SETUP.md) §5.
