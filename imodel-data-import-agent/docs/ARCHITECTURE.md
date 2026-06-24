# iModel Data Import Service — Architecture

> Job Framework–based architecture for centralizing **all** iModel data retrieval and
> processing in a Node.js (iTwin.js) agent, while keeping **all database access** inside
> DImES / DIES.

---

## 1. Goals & Constraints

| # | Requirement | How it is met |
|---|-------------|---------------|
| 1 | One component owns iModel retrieval (element props, aspect props, geometry) | The **Node.js agent** opens a read-only checkpoint and extracts everything via the native iTwin.js kernel + ECSql. |
| 2 | Migrate element/aspect fetch logic out of .NET | The ECSql + property-kind logic in `ECSqlQueryBuilder.cs` is ported to `src/services/ecsql-queries.ts` and run directly against the iModel. |
| 3 | **Node has NO direct database access** | Node never opens a DB connection. It receives a **JobSpec** as job parameters and pushes processed batches to the **DImES Staging API** over HTTP. |
| 4 | All DB operations stay in DImES/DIES | DImES is the only component holding Core DB / Staging DB connection strings. It loads mapping config and writes rows. |
| 5 | Job lifecycle via Job Framework | The **.NET console app** is the Job Framework *client* (`JobFrameworkClient.cs`). The Node agent is the registered **agent** (`agent-job-registration.yaml`). |

---

## 2. Components

| Component | Tech | Responsibility | DB access |
|-----------|------|----------------|-----------|
| **.NET Console App** | C# / .NET 8 | Job Framework **client**. Reads Core DB to build a `JobSpec` (mapped classes + property lists + geometry mode), creates the job, monitors status. | Core DB (read, to build spec) |
| **Job Framework** | Bentley platform | Schedules/starts the Node agent, injects job parameters, tracks status/retries. | — |
| **Node.js Agent** (`iModel Data Import Service`) | Node 20 / iTwin.js 4.x | Receives `JobSpec`, opens checkpoint, extracts element + aspect + geometry, geolocates, pages, pushes batches to DImES, reports progress. | **None** |
| **DImES Staging API** | C# / ASP.NET | Receives feature batches, loads mapping config from Core DB, applies mapping, writes to Staging DB. **Only DB owner.** | Core DB + Staging DB |

---

## 3. Component Interaction Diagram

```mermaid
flowchart LR
    User([User]) -->|1. import --itwin ... --class ...| Console

    subgraph DotNet["`.NET Console App  (Job Framework Client)`"]
        Console[JobFrameworkClient.cs]
        SpecBuilder[JobSpec builder<br/>reads Core DB mapping]
    end

    subgraph JF["Job Framework (Bentley platform)"]
        Scheduler[Scheduler / Queue]
        StatusStore[(Job status store)]
    end

    subgraph Agent["Node.js  iModel Data Import Service  (Agent)"]
        Compute[_computeAgent core]
        Retrieve[Retrieval services<br/>element / aspect / geometry]
        Geo[ECEF geolocation]
        Pager[Batch / pagination]
        StagingClient[DImES staging client]
        StatusClient[Job status client]
    end

    subgraph DImES["DImES / DIES  (Staging API — only DB access)"]
        StagingApi[/POST /staging/batches/]
        Mapper[Mapping engine<br/>reads Core DB]
    end

    iModel[(iModel<br/>checkpoint)]
    CoreDB[(Core DB)]
    StagingDB[(Staging DB)]

    SpecBuilder --- CoreDB
    Console -->|2. createJob JobSpec| Scheduler
    Scheduler -->|3. start + inject params| Compute
    Compute --> Retrieve --> iModel
    Retrieve --> Geo
    Compute --> Pager --> StagingClient
    StagingClient -->|5. POST batch| StagingApi
    StagingApi --> Mapper --> CoreDB
    Mapper --> StagingDB
    Compute --> StatusClient -->|progress / complete| StatusStore
    Console -.->|4/8. poll status| StatusStore
```

---

## 4. End-to-End Sequence

```mermaid
sequenceDiagram
    autonumber
    actor User
    participant CLI as .NET Console (Client)
    participant Core as Core DB
    participant JF as Job Framework
    participant Agent as Node Agent
    participant IM as iModel Checkpoint
    participant DImES as DImES Staging API
    participant Stg as Staging DB

    User->>CLI: import --itwin --imodel --class --geometry-mode
    CLI->>Core: read mapped classes + property mappings
    Core-->>CLI: segments + property names
    CLI->>CLI: build JobSpec (classes, props, geometry mode, page size)
    CLI->>JF: createJob(JobSpec)
    JF-->>CLI: jobId (queued)

    JF->>Agent: start container + inject job params
    Agent->>IM: openCheckpoint(iTwin, iModel, changeset)
    loop for each class in JobSpec
        Agent->>IM: resolve element ids (ECSql)
        loop each page (pageSize)
            Agent->>IM: element props + aspect props + geometry
            Agent->>Agent: geolocate (ECEF→WGS84) + build WKT
            Agent->>DImES: POST /staging/batches (FeatureRecord[])
            DImES->>Core: load mapping config (class)
            DImES->>Stg: insert mapped feature + properties + geometry
            DImES-->>Agent: 202 Accepted (counts)
            Agent->>JF: report progress(processed/total)
        end
    end
    Agent->>JF: mark complete(succeeded)
    CLI->>JF: poll status → succeeded
    CLI-->>User: import complete (N features staged)
```

---

## 5. Data Contracts

These two contracts are the seams between components. They are defined in TypeScript
(`src/agent/contracts.ts`) and C# (`Services/JobFramework/JobModels.cs`) and **must stay in sync.**

### 5.1 `JobSpec` — .NET client → Job Framework → Node agent

```jsonc
{
  "jobId": "imp-2026-06-19-abc123",
  "iTwinId": "28544a3a-...",
  "iModelId": "d385b19f-...",
  "changesetId": "904d7b9d...",      // "" = latest
  "environment": "qa",
  "geometryMode": "point",            // "point" | "2d-footprint" | "none"
  "pageSize": 200,
  "chordTolerance": 0.01,
  "dimesStagingUrl": "https://qa-dimes.bentley.com",
  "classes": [
    {
      "className": "Deck__x005C__Deck", // Core DB segment leaf name
      "schema": "CivilDesignerProductsDynamic",
      "properties": ["UserLabel", "Placement", "Category", "AssetTag", "InstallDate"],
      "aspectClasses": []               // optional allow-list; empty = all aspects
    }
  ]
}
```

> The .NET client supplies a **flat** list of mapped source property names (read straight from
> Core DB). The **agent** splits them into element-level vs aspect-level using the iModel's own
> metadata — this is the `STEP 1b` split logic from `Program.cs`, migrated into Node so the
> client needs no iModel/RPC access. The **what** (mapped classes + names) is decided once by
> the client; the **how** (open iModel, classify, run ECSql, facet B-Reps, geolocate) lives
> only in the agent.

### 5.2 `StagingBatch` — Node agent → DImES Staging API

```jsonc
{
  "jobId": "imp-2026-06-19-abc123",
  "iTwinId": "28544a3a-...",
  "iModelId": "d385b19f-...",
  "changesetId": "904d7b9d...",
  "className": "Deck__x005C__Deck",
  "page": { "index": 0, "size": 200, "isLast": false },
  "features": [
    {
      "elementId": "0x2000000032b",
      "classFullName": "CivilDesignerProductsDynamic:Deck__x005C__Deck",
      "userLabel": "Deck-12",
      "properties": { "Placement__X": "...", "Category": "0x40", "...": "..." },
      "aspectProperties": { "AssetTag": "A-1024", "...": "..." },
      "geometry": { "type": "POINT", "wkt": "POINT(153.08 -30.32)", "source": "point→origin" }
    }
  ]
}
```

DImES maps `properties` + `aspectProperties` (raw source values) to target columns using the
Core DB mapping for `className`, then inserts the feature + geometry into the Staging DB.

### 5.3 Job status — Node agent → Job Framework

```jsonc
// progress
{ "jobId": "...", "state": "running", "className": "Deck__x005C__Deck",
  "processed": 400, "total": 1100, "page": 2 }
// completion
{ "jobId": "...", "state": "succeeded", "processed": 1100, "total": 1100 }
{ "jobId": "...", "state": "failed", "processed": 412, "total": 1100, "error": "..." }
```

---

## 6. Why this split

- **Single source of geometry truth** — only Node has the iTwin.js geometry kernel, so all
  B-Rep faceting, line extraction, and ECEF→WGS84 geolocation happen there.
- **DB isolation** — Node ships in a pod with *no* DB credentials. The blast radius of the
  internet-facing extraction agent never touches the database.
- **Mapping stays with the DB owner** — mapping rules live next to the Core DB they read, in
  DImES, so changing a mapping never requires redeploying the agent.
- **Job Framework parity** — mirrors the `changed-elements` reference: a thin **client**
  that creates jobs, a registered **agent** that does the compute (`_computeAgent`), and
  status reporting through the framework.

---

## 7. Module Map (Node agent)

```
itwinjs-geometry-extractor/            (npm: imodel-data-import-service)
├── src/
│   ├── agent/
│   │   ├── contracts.ts               # JobSpec, StagingBatch, FeatureRecord, JobProgress
│   │   ├── job-context.ts             # parse job params (env → CLI → appsettings)
│   │   ├── retry.ts                   # exponential-backoff retry helper
│   │   └── imodel-import-agent.ts     # _computeAgent core + CLI entrypoint
│   ├── services/
│   │   ├── ecsql-queries.ts           # ported query builders (element/aspect/metadata)
│   │   ├── element-properties.ts      # element-level property retrieval
│   │   ├── aspect-properties.ts       # aspect discovery + values
│   │   ├── geometry.ts                # extractGeometry → geolocate → WKT (point/footprint)
│   │   └── geo.ts                     # synchronous ECEF → WGS84 transform
│   ├── clients/
│   │   ├── dimes-staging-client.ts    # POST batches to DImES (no DB)
│   │   └── job-status-client.ts       # progress/completion callbacks
│   ├── extractor.ts                   # shared iTwin.js core (host + checkpoint + facet)
│   └── server.ts                      # local dev HTTP mode (unchanged)
├── deploy/                            # Dockerfile, k8s, job-framework, pipelines
└── docs/                             # this folder
```
