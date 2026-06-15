# Element Properties & Aspect Properties Merge Flow

## 1. WHERE ELEMENT PROPERTIES ARE RETRIEVED

### Location: **STEP 3 - Lines 364-394** (`Program.cs`)

```csharp
// STEP 3: loadElementProps (RPC call - parallel, up to 5 concurrent)
var elem = await rpcSvc.LoadElementGeometryAsync(
    elemId, rawToken, ct,
    urlChangeset: workingUrlCs,
    extractProps: ctx.ElementPropNames);  // ← Extract specific properties
    
// Result stored in:
elemResults[elementId] = elem;  // ← Dictionary of RpcIModelElement objects
```

**What happens in `LoadElementGeometryAsync`:**
- Makes RPC call to iModel backend with `wantGeometry: true`
- Extracts properties specified in `ctx.ElementPropNames` from the JSON response
- Stores them in `elem.Properties` dictionary (case-insensitive keys)
- Returns `RpcIModelElement` with:
  - `ElementId`: hex element ID
  - `UserLabel`: element name
  - `Properties`: Dictionary<string, string?> of element-level properties
  - `IModelCoordinates`: geometry coordinates
  - `GeometrySource`: how geometry was obtained

**File**: `Services/RpcIModelService.cs` lines 766-900

---

## 2. WHERE ASPECT PROPERTIES ARE RETRIEVED

### Location: **STEP 4 - Lines 399-428** (`Program.cs`)

```csharp
// STEP 4: queryRows for aspect properties (one RPC call per aspect class)
var aspectData = new Dictionary<string, Dictionary<string, string?>>();

foreach (var (aspectFull, aspectPropNames) in ctx.AspectPropertiesByClass)
{
    // Build ECSql query for aspect class (e.g., "BisCore.ElementOwnsMultiAspects")
    var (aspectSql, _) = ECSqlQueryBuilder.BuildAspectQuery(
        aSchema, aCls, aspectPropNames, ctx.AspectPropertyKinds,
        limit * 2, ctx.Schema, className);

    // Execute RPC query
    var aResult = await rpcSvc.QueryRowsAsync(aspectSql, rawToken, ct, urlChangeset: workingUrlCs);

    // Populate aspectData: elementId → { propName: value, ... }
    foreach (var row in aResult.Rows)
    {
        var eid = row.GetValueOrDefault("elementId")?.ToString();
        if (!aspectData.TryGetValue(eid, out var pd))
        {
            pd = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            aspectData[eid] = pd;
        }
        foreach (var pn in aspectPropNames)
            if (row.TryGetValue(pn, out var v)) 
                pd[pn] = v?.ToString();
    }
}
```

**Result structure:**
```
aspectData = {
  "0x1a3f": { "AspectProp1": "value1", "AspectProp2": "value2" },
  "0x2b4e": { "AspectProp1": "valueX", "AspectProp2": "valueY" },
  ...
}
```

---

## 3. WHERE THEY ARE MERGED

### Location: **STEP 5 - Lines 469-498** (`Program.cs`)

```csharp
// ┌─── MERGE POINT ─────────────────────────────────────────
foreach (var (elementId, elem) in elemResults)  // ← From STEP 3
{
    var featureId = await coreDb.InsertStagingFeatureAsync(...);
    stagedCount++;

    // ← MERGE HAPPENS HERE: Retrieve aspect props for this element
    aspectData.TryGetValue(elementId, out var aspectProps);

    // Stage mapped properties: try element-level first, fallback to aspect-level
    foreach (var mapping in ctx.Mappings)
    {
        var srcName = ctx.PropLookup.GetValueOrDefault(mapping.DataSegmentPropertyId, "");
        string? srcVal = null;
        
        if (!string.IsNullOrEmpty(srcName))
        {
            // ┌─── PRIORITY LOGIC: Element properties > Aspect properties ───┐
            // Try to get from ELEMENT properties first (STEP 3 results)
            if (!elem.Properties.TryGetValue(srcName, out srcVal) || srcVal == null)
            {
                // If not found or null, try ASPECT properties (STEP 4 results)
                aspectProps?.TryGetValue(srcName, out srcVal);
            }
            // └─────────────────────────────────────────────────────────────┘
        }

        var finalVal = srcVal;
        // Apply defaults and date logic if value still missing
        if (string.IsNullOrEmpty(finalVal) && !string.IsNullOrEmpty(mapping.DefaultValue))
            finalVal = mapping.DefaultValue;
        if (string.IsNullOrEmpty(finalVal) && mapping.UseCurrentDate)
            finalVal = DateTime.UtcNow.ToString("O");

        // Stage the final value to DB
        await coreDb.InsertStagingFeaturePropertyAsync(
            iTwinGuid, featureId, mapping.TargetPropertyId,
            ctx.Submission.BucketId, srcVal, finalVal);
    }
}
// └─────────────────────────────────────────────────────────────
```

---

## Property Resolution Priority (Lookup Order)

For each mapped property:

1. **Element-level property** (from `elem.Properties` - STEP 3)
   - Source: `LoadElementGeometryAsync` → iModel JSON response
   - Example: `CodeValue`, `UserLabel`, etc.
   
2. **Aspect property** (from `aspectProps` - STEP 4)
   - Source: ECSql aspect query results
   - Example: `ElementOwnsMultiAspects.SomeProperty`
   
3. **Mapping default value** (from `mapping.DefaultValue`)
   - If property not found in 1 or 2
   
4. **Current timestamp** (if `mapping.UseCurrentDate == true`)
   - If property still empty after 1-3

---

## Data Flow Diagram

```
┌──────────────────────────────────────────────────────────────────┐
│                     ELEMENT LOADING (STEP 3)                      │
│                      RPC: loadElementProps                         │
│                                                                    │
│  For each elementId:                                              │
│    ┌─────────────────────────────────────────────────┐            │
│    │ RpcIModelElement {                              │            │
│    │   ElementId: "0x1a3f"                           │            │
│    │   Properties: {                                 │            │
│    │     "CodeValue": "A123",                        │            │
│    │     "UserLabel": "My Element"                   │            │
│    │   }                                             │            │
│    │   IModelCoordinates: [[x,y], [x,y], ...]       │            │
│    │ }                                               │            │
│    └─────────────────────────────────────────────────┘            │
│           ↓                                                         │
│    elemResults[elementId] = elem                                  │
└──────────────────────────────────────────────────────────────────┘
                          ↓
              ┌───────────────────────────┐
              │   ASPECT LOADING (STEP 4) │
              │   RPC: queryRows          │
              │                           │
              │ For each aspect class:    │
              │   ┌─────────────────────┐ │
              │   │ SELECT elementId,   │ │
              │   │   AspectProp1,      │ │
              │   │   AspectProp2       │ │
              │   │ FROM Aspect         │ │
              │   │ WHERE ...           │ │
              │   └─────────────────────┘ │
              │           ↓               │
              │   aspectData[elementId]   │
              └───────────────────────────┘
                          ↓
        ┌─────────────────────────────────────────┐
        │    MERGE & STAGE (STEP 5)               │
        │                                          │
        │  For each elementId in elemResults:     │
        │    1. Get elem.Properties (STEP 3)      │
        │    2. Get aspectProps (STEP 4)          │
        │                                          │
        │    For each mapping:                    │
        │      srcVal = elem.Properties[srcName]  │
        │      if (srcVal == null)                │
        │        srcVal = aspectProps[srcName]    │
        │                                          │
        │    finalVal = srcVal or default or Now  │
        │                                          │
        │    → InsertStagingFeaturePropertyAsync  │
        └─────────────────────────────────────────┘
                          ↓
                    ┌──────────┐
                    │ DB Table │
                    │  staging │
                    └──────────┘
```

---

## Key Points

| Aspect | Details |
|--------|---------|
| **Element Properties Source** | `LoadElementGeometryAsync()` → RPC `loadElementProps` call |
| **Element Properties Stored In** | `elem.Properties` Dictionary (case-insensitive) |
| **Aspect Properties Source** | `QueryRowsAsync()` → RPC ECSql queries per aspect class |
| **Aspect Properties Stored In** | `aspectData[elementId]` Dictionary (case-insensitive) |
| **Merge Location** | **STEP 5**, lines 476-498, inside the staging loop |
| **Merge Logic** | Try element first → fallback to aspect → fallback to default/timestamp |
| **When Merged** | **Per element**, as we iterate through `elemResults` |
| **Priority** | Element-level wins; aspect is fallback only |

---

## Example Walkthrough

**Scenario**: Element `0x1a3f` with mapped property `CodeValue`

```
STEP 3 (loadElementProps):
  elem.Properties = {
    "CodeValue": "A123",        ← Found!
    "UserLabel": "Asset X"
  }

STEP 4 (queryRows aspects):
  aspectData["0x1a3f"] = {
    "CodeValue": "ASPECT-456",  ← Also has it!
    "Location": "Building-5"
  }

STEP 5 (merge & stage):
  srcVal = elem.Properties["CodeValue"]  = "A123"      ← Use this!
  (Don't check aspectData because found in element)
  
  → Stage "A123" to DB
```

If element property was missing:
```
STEP 5 (merge & stage):
  srcVal = elem.Properties["CodeValue"]  = null        ← Not found
  if (srcVal == null)
    srcVal = aspectData["0x1a3f"]["CodeValue"] = "ASPECT-456"  ← Use this!
  
  → Stage "ASPECT-456" to DB
```

