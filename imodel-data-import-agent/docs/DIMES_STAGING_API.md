# DImES Staging API — Contract

The DImES Staging API is the **only** component with database access. The Node agent pushes
processed, geolocated feature batches here; DImES loads the mapping configuration from the
**Core DB**, applies it, and writes rows to the **Staging DB**.

> The agent holds no DB connection. If this API is unreachable, nothing is staged — by design.

---

## Endpoints

### `GET /health`
Liveness probe. The agent calls this before processing and warns if it fails.

**200** → `{ "status": "ok" }`

---

### `POST /staging/batches`
Receive one page of features for a single class and stage them.

**Headers**

| Header | Value |
|--------|-------|
| `Content-Type` | `application/json` |
| `Authorization` | `Bearer <service token>` (optional, env-specific) |

**Request body** — `StagingBatch`

```jsonc
{
  "jobId": "imp-20260619-101500-ab12cd34",
  "iTwinId": "28544a3a-f6fa-45cd-bb92-b43a54a8812f",
  "iModelId": "d385b19f-032d-4821-b76b-56f2b54e508a",
  "changesetId": "904d7b9d36f9d5abfc9f69ed1744dd4bc6c6afdf",
  "className": "Deck__x005C__Deck",
  "page": { "index": 0, "size": 200, "isLast": false },
  "features": [
    {
      "elementId": "0x2000000032b",
      "classFullName": "CivilDesignerProductsDynamic:Deck__x005C__Deck",
      "userLabel": "Deck-12",
      "properties": {
        "UserLabel": "Deck-12",
        "Category": "0x40",
        "Placement__X": "330000.12",
        "Placement__Y": "6630000.55"
      },
      "aspectProperties": {
        "AssetTag": "A-1024",
        "InstallDate": "2025-03-01"
      },
      "geometry": {
        "type": "POINT",
        "wkt": "POINT(153.08000000 -30.32000000)",
        "source": "point→origin"
      }
    }
  ]
}
```

**Response** — `StagingBatchResult`

```jsonc
{ "received": 200, "staged": 198, "geometriesStaged": 187, "skipped": 2, "errors": [] }
```

| Status | Meaning |
|--------|---------|
| **202 Accepted** | Batch staged (fully or partially — see `skipped`/`errors`). |
| **400 Bad Request** | Malformed batch (missing iTwinId/className/etc.). |
| **404 Not Found** | No mapping configuration for `iTwinId` + `className`. |
| **5xx** | Transient/server error — the **agent retries** with exponential backoff. |

**Idempotency** — `jobId + className + page.index` uniquely identifies a batch. DImES should
treat a repeated batch as an upsert (the agent may re-post after a transient failure).

---

## Mapping behavior (DImES-side)

For each batch, DImES:

1. Looks up the **data segment** for (`iTwinId`, `className`) and its **feature-type submission**
   (bucket).
2. Loads **property mappings** (`source property → target property`, defaults, formulas,
   `useCurrentDate`, duplicate-detection) from the Core DB.
3. For each feature: inserts a staging feature row, then for each mapping resolves the source
   value from `properties` (element-level) **or** `aspectProperties` (aspect-level), applies
   default/date/formula, and inserts a staging property row.
4. If `geometry` is present, inserts the geometry (already WGS84 WKT) against the feature.

This is exactly the logic that currently lives in `Program.cs` `STEP 5`; in the target
architecture it moves behind this API so the database stays isolated in DImES.

---

## Reference controller (ASP.NET, illustrative)

> **Already implemented for local dev.** The console app ships a working stand-in of this
> contract in `Services/JobFramework/DimesStubRunner.cs`, hosted via `HttpListener` and run with
> `dotnet run -- dimes-stub`. It reuses the exact `CoreDbService` mapping + Staging DB writers
> shown below (the same logic as `Program.cs` STEP 5). Point `JobFramework:DimesStagingUrl` at the
> real DImES service when it's ready and stop running the stub.

This sketch shows DImES reusing the existing `CoreDbService` mapping methods. It is an ASP.NET
illustration of the same logic the built-in stub already performs.

```csharp
[ApiController]
[Route("staging")]
public sealed class StagingBatchController : ControllerBase
{
    private readonly CoreDbService _coreDb;
    public StagingBatchController(CoreDbService coreDb) => _coreDb = coreDb;

    [HttpGet("/health")]
    public IActionResult Health() => Ok(new { status = "ok" });

    [HttpPost("batches")]
    public async Task<IActionResult> PostBatch([FromBody] StagingBatch batch, CancellationToken ct)
    {
        if (batch is null || string.IsNullOrEmpty(batch.ITwinId) || string.IsNullOrEmpty(batch.ClassName))
            return BadRequest(new { error = "iTwinId and className are required." });

        var iTwinGuid = Guid.Parse(batch.ITwinId);

        // 1) Resolve the segment + submission for this class (Core DB).
        var segment = await _coreDb.GetDataSegmentByClassNameAsync(iTwinGuid, batch.ClassName);
        if (segment is null) return NotFound(new { error = $"No mapping for class '{batch.ClassName}'." });

        var submission = await _coreDb.GetFeatureTypeSubmissionAsync(iTwinGuid, segment.FeatureTypeId);
        if (submission is null) return NotFound(new { error = "No feature-type submission." });

        // 2) Load mappings + the source-property-name lookup (Core DB).
        var mappings  = await _coreDb.GetPropertyMappingsAsync(iTwinGuid, segment.Id);
        var segProps  = await _coreDb.GetSegmentPropertiesAsync(iTwinGuid, segment.Id);
        var propLookup = segProps.ToDictionary(p => p.Id, p => p.Name);

        int staged = 0, geom = 0, skipped = 0;
        var errors = new List<string>();

        // 3) Stage each feature (Staging DB).
        foreach (var f in batch.Features)
        {
            try
            {
                var featureId = await _coreDb.InsertStagingFeatureAsync(
                    iTwinGuid, submission.Id, submission.BucketId);

                foreach (var m in mappings)
                {
                    var srcName = propLookup.GetValueOrDefault(m.DataSegmentPropertyId, "");
                    string? srcVal = null;
                    if (!string.IsNullOrEmpty(srcName))
                        srcVal = f.Properties.GetValueOrDefault(srcName)
                              ?? f.AspectProperties.GetValueOrDefault(srcName);

                    var finalVal = srcVal;
                    if (string.IsNullOrEmpty(finalVal) && !string.IsNullOrEmpty(m.DefaultValue)) finalVal = m.DefaultValue;
                    if (string.IsNullOrEmpty(finalVal) && m.UseCurrentDate) finalVal = DateTime.UtcNow.ToString("O");

                    await _coreDb.InsertStagingFeaturePropertyAsync(
                        iTwinGuid, featureId, m.TargetPropertyId, submission.BucketId, srcVal, finalVal);
                }

                if (f.Geometry is not null && !string.IsNullOrEmpty(f.Geometry.Wkt))
                {
                    await _coreDb.InsertStagingFeatureGeometryAsync(
                        iTwinGuid, featureId, submission.BucketId, f.Geometry.Type, f.Geometry.Wkt);
                    geom++;
                }
                staged++;
            }
            catch (Exception ex)
            {
                skipped++;
                errors.Add($"{f.ElementId}: {ex.Message}");
            }
        }

        return Accepted(new { received = batch.Features.Count, staged, geometriesStaged = geom, skipped, errors });
    }
}
```

> `GetDataSegmentByClassNameAsync` is the one small helper to add to `CoreDbService` (a
> metadata-`className` lookup over `GetAllDataSegmentsAsync`); every other method already exists.
