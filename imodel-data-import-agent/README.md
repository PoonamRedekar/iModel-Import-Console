# iModel Data Import Service

> npm package: `imodel-data-import-service` — formerly the *iTwin.js geometry extractor*.

The dedicated component responsible for retrieving and processing **all** iModel data —
**element properties, aspect properties, and geometry** — and pushing it to the **DImES staging
API**. It runs as a **Job Framework agent**: the .NET console app (the Job Framework *client*)
builds a `JobSpec` from the Core DB mapping and asks the framework to run this agent, which
opens a read-only checkpoint, pages through elements, geolocates geometry to WGS84, and posts
processed batches to DImES.

**The agent holds no database connection** — all DB access stays in DImES/DIES.

It opens a **read-only V2 checkpoint** streamed directly from cloud storage (no briefcase
download, no write lease). Configuration is **self-contained**: **environment variables** in a
pod, or this package's own `appsettings(.Development).json` for local development (credentials
only — it does not depend on the .NET app's settings).

## Documentation

| Doc | What |
|-----|------|
| [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) | Components, interaction + sequence diagrams, data contracts |
| [`docs/WORKFLOW.md`](docs/WORKFLOW.md) | End-to-end import workflow, step by step |
| [`docs/SETUP.md`](docs/SETUP.md) | Local setup + running the agent against a real iModel |
| [`docs/CONFIGURATION.md`](docs/CONFIGURATION.md) | Every config knob (env vars, JobSpec, appsettings) |
| [`docs/DEPLOYMENT.md`](docs/DEPLOYMENT.md) | Docker, Kubernetes, Job Framework registration, CI/CD |
| [`docs/DIMES_STAGING_API.md`](docs/DIMES_STAGING_API.md) | The staging API contract the agent posts to |

## Quick start — run the agent locally

```powershell
cd itwinjs-geometry-extractor
npm install
npm run build
# Point at a DImES staging endpoint and import one mapped class (point geometry):
node lib/agent/imodel-import-agent.js --class Deck__x005C__Deck --dimes-url http://localhost:5080
```

Or drive it through the Job Framework client (.NET), which builds the JobSpec from Core DB:

```powershell
# from the repo root
dotnet run -- import-job --dry-run                    # preview the JobSpec
dotnet run -- import-job --geometry-mode 2d-footprint --watch
```

---

## Local development tools (geometry only)

The original geometry CLI and HTTP service are retained for local extraction/validation. They
share the same iTwin.js core (`extractor.ts`) as the agent.

## Prerequisites

- Node.js 18+ and npm
- Network access to the iTwin Platform QA/DEV APIs
- The service client (`imodel-scanner-console-app`) must have access to the iModel

## Install & build

```powershell
cd itwinjs-geometry-extractor
npm install
npm run build
```

## Run the geometry CLI

Extract specific elements (use the IDs from `raw-geometry/`):

```powershell
node lib/extract-geometry.js --ids "0x2000000032b,0x2000000046a"
```

> **PowerShell:** always **quote** a comma-separated `--ids` list. Unquoted, PowerShell
> evaluates `0x...,0x...` as an array of numbers and passes them as decimals. The tool
> normalizes ids to hex anyway, but quoting avoids surprises.

Extract a whole class:

```powershell
node lib/extract-geometry.js --class "CivilDesignerProductsDynamic:Deck__x005C__Deck" --limit 12
```

Any 3D elements up to a limit:

```powershell
node lib/extract-geometry.js --limit 50
```

Finer mesh (smaller chord tolerance in metres):

```powershell
node lib/extract-geometry.js --ids 0x2000000032b --tol 0.005
```

Verbose native logging (kernel / checkpoint diagnostics):

```powershell
node lib/extract-geometry.js --ids 0x2000000032b --verbose
```

Switch environment (default `qa`):

```powershell
$env:ITWIN_ENV = "dev"; node lib/extract-geometry.js --ids 0x...
```

## Output

The CLI writes a **single JSON document to stdout** (diagnostics go to stderr), so you can pipe
or redirect it:

```powershell
node lib/extract-geometry.js --class "CivilDesignerProductsDynamic:Deck__x005C__Deck" --limit 12 > decks.json
```

The document is `{ count, chordTolerance, elements: [ ... ] }`. Each element carries metadata, a
geometry-stream summary, and the **facetted mesh** (`point[]` + `pointIndex[]` in iModel-JSON) —
the complete shape, including B-Rep solids. It also records any `lines` (for sheet/wire bodies)
and `partReferences` (shared `GeometryPart` geometry) so nothing is silently missed.

> The CLI no longer writes per-element files to disk. For production imports use the **agent**
> (`lib/agent/imodel-import-agent.js`), which streams geolocated geometry straight to DImES.

## HTTP service (call from .NET)

Instead of running the CLI per element, run a small **always-on service** that opens the
checkpoint **once** and stays warm, then answers geometry requests over HTTP/JSON. This is how
the .NET console app gets complete geometry without a Bentley geometry kernel.

Start it (default port `3001`, override with `PORT`):

```powershell
npm run build
npm run serve
```

Routes:

| Method | Route | Body | Returns |
| --- | --- | --- | --- |
| `GET` | `/health` | — | `{ status, env, iTwinId, iModelId, changeset }` |
| `POST` | `/geometry` | `{ "ids": ["0x..."], "tol": 0.01 }` or `{ "class": "Schema:Class", "limit": 25, "tol": 0.01 }` | `{ count, elapsedMs, chordTolerance, elements: [ ... ] }` |

Quick test with PowerShell:

```powershell
$body = @{ ids = @('0x2000000032b','0x2000000046a'); tol = 0.01 } | ConvertTo-Json
Invoke-RestMethod http://localhost:3001/geometry -Method Post -ContentType 'application/json' -Body $body
```

From the .NET app, use `Services/ITwinGeometryClient.cs`:

```csharp
using var geom = new ITwinGeometryClient(); // http://localhost:3001
if (!await geom.IsHealthyAsync(ct))
    throw new InvalidOperationException("Start the geometry service: npm run serve");

var result = await geom.GetGeometryByIdsAsync(
    new[] { "0x2000000032b", "0x2000000046a" }, chordTolerance: 0.01, ct);

foreach (var el in result.Elements)
{
    Console.WriteLine($"{el.ElementId}: {el.Meshes.TotalTriangles} triangles");
    var mesh = el.Meshes.Polyfaces[0].IModelJson.GetProperty("indexedMesh");
    var points = mesh.GetProperty("point");      // [[x,y,z], ...] world coords
    var pointIndex = mesh.GetProperty("pointIndex"); // 1-based, 0-terminated loops
}
```

## Notes

- Uses a **read-only checkpoint** — the native block cache under `.cache/` streams only the
  data touched; the first access to an element warms the cache, subsequent runs are fast.
- The **service** opens the checkpoint once at startup; after that, requests are typically a
  few tens of milliseconds (e.g. two Decks in ~27 ms warm vs. ~15 s cold open).
- `--tol` trades accuracy vs. file size: smaller = more triangles.
- Package versions target iTwin.js **4.x**; adjust in `package.json` if your tenant requires a different line.
