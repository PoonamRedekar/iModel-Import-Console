# iModel Data Import Agent

> npm package: `imodel-data-import-agent`.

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
cd imodel-data-import-agent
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

## Notes

- The agent opens a **read-only checkpoint** — the native block cache under `.cache/` streams
  only the data touched; the first access warms the cache, subsequent runs are fast.
- Geometry faceting trades accuracy vs. size via the JobSpec `chordTolerance` (smaller = more
  triangles).
- Package versions target iTwin.js **4.x**; adjust in `package.json` if your tenant requires a
  different line.
- The standalone geometry CLI (`extract-geometry.ts`) and HTTP service (`server.ts`) were
  removed when this package became the dedicated import agent; recover them from git history if
  ad-hoc geometry extraction is ever needed.
