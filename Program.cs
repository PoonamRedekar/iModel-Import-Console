using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using iModelImportConsole.Auth;
using iModelImportConsole.Config;
using iModelImportConsole.Services;

// ── TRIAL fast-path ──────────────────────────────────────────────────────────
// `dotnet run -- trial-centerline [--limit 6] [--tol 0.05] [--dry-run]`
// Processes a few Deck elements: geometry → centerline → staging, bypassing the
// full pipeline so the result can be verified quickly in the staging table.
if (args.Length > 0 && args[0].Equals("trial-centerline", StringComparison.OrdinalIgnoreCase))
    return await TrialCenterlineRunner.RunAsync(args.Skip(1).ToArray());

// ── VALIDATION fast-path ─────────────────────────────────────────────────────
// `dotnet run -- trial-validate-imodel [--itwin <guid>] [--imodel <guid>] [--limit 200] [--dry-run]`
// Validates the geometry → centerline approach on a DIFFERENT iModel, staging into the
// standalone test table `staging_import_testimodel_geometries`. Fully isolated from the
// real mapping/staging workflow (no Core DB mapping lookups, no property staging).
if (args.Length > 0 && args[0].Equals("trial-validate-imodel", StringComparison.OrdinalIgnoreCase))
    return await TrialValidateImodelRunner.RunAsync(args.Skip(1).ToArray());

// ── IMPORT JOB fast-path (Job Framework client) ──────────────────────────────
// `dotnet run -- import-job [--class Deck] [--geometry-mode point|2d-footprint] [--dry-run] [--watch]`
// Builds a JobSpec from the Core DB mapping and asks the Job Framework to run the Node agent
// (imodel-data-import-agent). The .NET app is ONLY the client here — all iModel retrieval
// happens in the agent, all DB writes happen in DImES.
if (args.Length > 0 && args[0].Equals("import-job", StringComparison.OrdinalIgnoreCase))
    return await ImportJobRunner.RunAsync(args.Skip(1).ToArray());

// `dotnet run -- import-job-status --job <jobId>` — poll/print a job's current status.
if (args.Length > 0 && args[0].Equals("import-job-status", StringComparison.OrdinalIgnoreCase))
    return await ImportJobRunner.StatusAsync(args.Skip(1).ToArray());

// ── DImES STAND-IN fast-path (temporary) ─────────────────────────────────────
// `dotnet run -- dimes-stub [--url http://localhost:5080/] [--env qa]`
// Hosts the DImES staging endpoints (GET /health, POST /staging/batches) inside this console
// app until the real DImES service exists. The Node agent posts batches here and we stage them
// using the existing Core DB mapping + Staging DB writers. Swap JobFramework:DimesStagingUrl to
// the real DImES URL when it's ready and stop running this command.
if (args.Length > 0 && args[0].Equals("dimes-stub", StringComparison.OrdinalIgnoreCase))
    return await DimesStubRunner.RunAsync(args.Skip(1).ToArray());

// ── SERVE fast-path (console API + DImES stand-in) ───────────────────────────
// `dotnet run -- serve [--url http://localhost:5080/] [--env qa]`
// The all-in-one host: POST /import triggers a Job Framework job (via JobFrameworkClient) so you
// never run the agent by hand; GET /import/{jobId} reports status; POST /staging/batches receives
// the agent's batches (the temporary DImES stand-in). One process drives the whole round-trip.
if (args.Length > 0 && args[0].Equals("serve", StringComparison.OrdinalIgnoreCase))
    return await ImportApiRunner.RunAsync(args.Skip(1).ToArray());

//  Command-line options 
var envOption = new Option<string>("--env", () => "qa", "Environment: dev or qa");
var limitOption = new Option<int>("--limit", () => 1000, "Max elements to load per ECClass");
var classOption = new Option<string?>("--class", () => null, "Filter by ECClass name (e.g., Deck, Column). null = all classes");
var geometryModeOption = new Option<string?>(
    "--geometry-mode",
    () => null,
    "Geometry to stage: 'point' (placement origin → geolocated POINT, default) or " +
    "'2d-footprint' (decode the actual element geometry → LINE / MULTILINESTRING / POLYGON). " +
    "Falls back to Defaults:GeometryMode in appsettings, then 'point'.");

var rootCommand = new RootCommand("iModel Import Console  Stage iModel data via RPC")
{
    envOption, limitOption, classOption, geometryModeOption
};

rootCommand.SetHandler(async (context) =>
{
    var env = context.ParseResult.GetValueForOption(envOption)!;
    var limit = context.ParseResult.GetValueForOption(limitOption);
    var classFilter = context.ParseResult.GetValueForOption(classOption);
    var geometryModeRaw = context.ParseResult.GetValueForOption(geometryModeOption);
    var ct = context.GetCancellationToken();

    //  Load config ─
    var config = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: false)
        .AddJsonFile("appsettings.Development.json", optional: true)
        .Build();

    var envConfig = new EnvironmentConfig();
    config.GetSection($"Environments:{env}").Bind(envConfig);
    if (string.IsNullOrEmpty(envConfig.Authority))
    {
        Console.WriteLine($"[ERROR] Environment '{env}' not found in appsettings.json");
        context.ExitCode = 1;
        return;
    }

    var defaults = config.GetSection("Defaults");
    var iTwinId = defaults["ITwinId"]!;
    var iModelId = defaults["IModelId"]!;
    var changesetId = defaults["ChangesetId"]!;

    // Resolve geometry mode: explicit --geometry-mode wins, else Defaults:GeometryMode,
    // else 'point'. 'point' stages the geolocated placement origin as a POINT (default);
    // '2d-footprint' decodes the actual element geometry into LINE / POLYGON footprints.
    var geometryMode = NormalizeGeometryMode(geometryModeRaw ?? defaults["GeometryMode"]);
    Console.WriteLine($"  Geometry mode         : {geometryMode}" +
        (geometryMode == "point"
            ? "  (placement origin \u2192 POINT)"
            : "  (decode element geometry \u2192 2D footprint)"));

    Console.WriteLine("");
    Console.WriteLine("       iModel Import Console  RPC Staging           ");
    Console.WriteLine("");
    Console.WriteLine($"  Environment : {env.ToUpper()}");
    Console.WriteLine($"  Base URL    : {envConfig.ApiBaseUrl}");
    Console.WriteLine($"  iTwinId     : {iTwinId}");
    Console.WriteLine($"  iModelId    : {iModelId}");
    Console.WriteLine($"  ChangesetId : {changesetId}");
    Console.WriteLine($"  Limit       : {limit} element(s) per class");
    Console.WriteLine();

    try
    {
        //  0. Authenticate 
        Console.WriteLine("[INFO] Authenticating...");
        var (rawToken, expiresIn) = await TokenManager.AcquireClientCredentialsTokenAsync(envConfig, ct);
        Console.WriteLine($"[INFO] Token acquired (valid {expiresIn / 60} min)");

        //  0b. Fetch changeset index 
        // The RPC backend needs changeset.index to locate the nearest checkpoint.
        // Without it the backend cannot determine ordering and returns "iModel not found".
        int changesetIndex = 0;
        try
        {
            using var csHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            csHttp.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", rawToken);
            csHttp.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.bentley.itwin-platform.v2+json");
            var csUrl = $"{envConfig.ApiBaseUrl}/imodels/{iModelId}/changesets/{changesetId}";
            var csResp = await csHttp.GetAsync(csUrl, ct);
            if (csResp.IsSuccessStatusCode)
            {
                var csJson = await csResp.Content.ReadAsStringAsync(ct);
                using var csDoc = JsonDocument.Parse(csJson);
                var csRoot = csDoc.RootElement;
                // response: { "changeset": { "index": 14, ... } }
                if (csRoot.TryGetProperty("changeset", out var csEl) &&
                    csEl.TryGetProperty("index", out var idxEl))
                    changesetIndex = idxEl.GetInt32();
            }
            Console.WriteLine($"[INFO] Changeset index: {changesetIndex}");
        }
        catch (Exception ex) { Console.WriteLine($"[WARN] Could not fetch changeset index: {ex.Message}"); }

        //  1. Probe RPC connection variants 
        // Try mode 1/2 × full-changeset/empty-latest to find what the backend accepts.
        Console.WriteLine();
        Console.WriteLine("[PROBE] Finding a working RPC connection variant...");
        Console.WriteLine($"  {"Variant",-46} {"Result",-10}");
        Console.WriteLine($"  {new string('-', 46)} {new string('-', 10)}");

        var probeVariants = new (int Mode, string UrlCs, string Desc)[]
        {
            (1, changesetId, $"mode=1  cs={changesetId[..Math.Min(8,changesetId.Length)]} (full hash)"),
            (1, "",          "mode=1  cs=latest (no changeset segment)      "),
            (2, changesetId, $"mode=2  cs={changesetId[..Math.Min(8,changesetId.Length)]} (full hash)"),
            (2, "",          "mode=2  cs=latest (no changeset segment)      "),
        };

        int workingMode = -1;
        string workingUrlCs = changesetId;

        foreach (var (vMode, vUrlCs, vDesc) in probeVariants)
        {
            Console.Write($"  {vDesc,-46} ");
            using var probe = new RpcIModelService(
                new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) },
                envConfig.ApiBaseUrl, iTwinId, iModelId, changesetId,
                mode: vMode, changesetIndex: changesetIndex);
            try
            {
                var r = await probe.QueryRowsAsync(
                    "SELECT e.ECInstanceId FROM BisCore.Element e LIMIT 1",
                    rawToken, ct, urlChangeset: vUrlCs);

                if (r.IsSuccess)
                {
                    Console.WriteLine(" OK");
                    workingMode = vMode;
                    workingUrlCs = vUrlCs;
                    break;
                }
                Console.WriteLine($" RPC status={r.Status} {r.ErrorMessage}");
            }
            catch (System.Net.Http.HttpRequestException ex)
            {
                var shortMsg = ex.Message.Length > 90 ? ex.Message[..90] + "" : ex.Message;
                Console.WriteLine($" {shortMsg}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($" {ex.GetType().Name}: {ex.Message[..Math.Min(70, ex.Message.Length)]}");
            }
        }

        Console.WriteLine();

        if (workingMode == -1)
        {
            Console.WriteLine("[ERROR] All 4 RPC connection variants failed.");
            Console.WriteLine("        Possible causes:");
            Console.WriteLine("          1. Service account not added as iTwin participant (RBAC)");
            Console.WriteLine("          2. No checkpoint available for this iModel/changeset");
            Console.WriteLine("          3. Token missing required scope (itwin-platform)");
            context.ExitCode = 1;
            return;
        }

        var csDisplay = string.IsNullOrEmpty(workingUrlCs) ? "(latest)" : workingUrlCs[..Math.Min(12, workingUrlCs.Length)] + "";
        Console.WriteLine($"[INFO] Using mode={workingMode}  urlChangeset={csDisplay}  x-protocol-version:2");

        using var rpcSvc = new RpcIModelService(
            new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) },
            envConfig.ApiBaseUrl, iTwinId, iModelId, changesetId,
            mode: workingMode, changesetIndex: changesetIndex);

        //  2. Load Core DB mapped ECClasses 
        Console.WriteLine($"\n[STEP 1] Loading mapped ECClasses from Core DB...");
        var dbConfig = new DatabaseConfig();
        config.GetSection("Database").Bind(dbConfig);
        var coreDb = new CoreDbService(dbConfig);
        var allSegments = await coreDb.GetAllDataSegmentsAsync(Guid.Parse(iTwinId));

        var allMappedClassNames = allSegments
            .Where(s => !string.IsNullOrEmpty(s.Metadata))
            .Select(s =>
            {
                try
                {
                    using var metaDoc = JsonDocument.Parse(s.Metadata!);
                    return metaDoc.RootElement.TryGetProperty("className", out var cn)
                        ? cn.GetString() : null;
                }
                catch { return null; }
            })
            .Where(cn => !string.IsNullOrEmpty(cn))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList()!;

        if (allMappedClassNames.Count == 0)
        {
            Console.WriteLine("[WARN] No mapped ECClasses found in Core DB for this iTwin  nothing to process.");
            context.ExitCode = 1;
            return;
        }

        Console.WriteLine($"[INFO] {allMappedClassNames.Count} mapped ECClass(es) found");

        //  Load staging context per mapped segment via RPC queryRows 
        Console.WriteLine("[STEP 1b] Loading staging context + property metadata via RPC queryRows...");
        var iTwinGuid = Guid.Parse(iTwinId);

        var stagingContexts = new Dictionary<string, (
            DataSegmentInfo Segment,
            FeatureTypeSubmissionInfo? Submission,
            List<PropertyMappingInfo> Mappings,
            Dictionary<Guid, string> PropLookup,
            List<string> ElementPropNames,
            Dictionary<string, List<string>> AspectPropertiesByClass,
            Dictionary<string, int> AspectPropertyKinds,
            string Schema)>(StringComparer.OrdinalIgnoreCase);

        foreach (var segment in allSegments)
        {
            string? segCn = null;
            if (!string.IsNullOrEmpty(segment.Metadata))
            {
                try
                {
                    using var m = JsonDocument.Parse(segment.Metadata);
                    segCn = m.RootElement.TryGetProperty("className", out var cv) ? cv.GetString() : null;
                }
                catch { }
            }
            if (string.IsNullOrEmpty(segCn)
                || !allMappedClassNames.Any(cn => string.Equals(cn, segCn, StringComparison.OrdinalIgnoreCase)))
                continue;

            var sub = await coreDb.GetFeatureTypeSubmissionAsync(iTwinGuid, segment.FeatureTypeId);
            var segProps = await coreDb.GetSegmentPropertiesAsync(iTwinGuid, segment.Id);
            var maps = await coreDb.GetPropertyMappingsAsync(iTwinGuid, segment.Id);
            var lookup = segProps.ToDictionary(p => p.Id, p => p.Name);
            var allPropNames = segProps.Select(p => p.Name).ToList();

            // Resolve schema name via RPC
            string schema = "BisCore";
            var schemaResult = await rpcSvc.QueryRowsAsync(
                $"SELECT DISTINCT ec_classname(e.ECClassId,'s') AS SchemaName " +
                $"FROM BisCore.GeometricElement3d e WHERE ec_classname(e.ECClassId,'c') = '{segCn}' LIMIT 1",
                rawToken, ct, urlChangeset: workingUrlCs);
            if (schemaResult.IsSuccess && schemaResult.Rows.Count > 0)
                schema = schemaResult.Rows[0].GetValueOrDefault("SchemaName")?.ToString() ?? "BisCore";

            // Element-level property kinds via RPC
            var propertyKinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var metaResult = await rpcSvc.QueryRowsAsync(
                ECSqlQueryBuilder.BuildPropertyMetadataQuery(schema, segCn),
                rawToken, ct, urlChangeset: workingUrlCs);
            if (metaResult.IsSuccess)
                foreach (var row in metaResult.Rows)
                {
                    var pn = row.GetValueOrDefault("PropertyName")?.ToString();
                    if (!string.IsNullOrEmpty(pn) && int.TryParse(row.GetValueOrDefault("PropertyKind")?.ToString(), out var kind))
                        propertyKinds[pn] = kind;
                }

            // Aspect class discovery via RPC
            var aspectClasses = new List<(string Schema, string ClassName, string ClassId)>();
            var aspectDiscResult = await rpcSvc.QueryRowsAsync(
                ECSqlQueryBuilder.BuildAspectDiscoveryQuery(schema, segCn),
                rawToken, ct, urlChangeset: workingUrlCs);
            if (aspectDiscResult.IsSuccess)
                foreach (var row in aspectDiscResult.Rows)
                {
                    var aSch = row.GetValueOrDefault("AspectSchemaName")?.ToString();
                    var aCls = row.GetValueOrDefault("AspectClassName")?.ToString();
                    var aCid = row.GetValueOrDefault("AspectClassId")?.ToString();
                    if (!string.IsNullOrEmpty(aSch) && !string.IsNullOrEmpty(aCls) && !string.IsNullOrEmpty(aCid))
                        aspectClasses.Add((aSch, aCls, aCid));
                }

            // Aspect property kinds via RPC
            var aspectPropertyMap = new Dictionary<string, (string Schema, string ClassName)>(StringComparer.OrdinalIgnoreCase);
            var aspectPropertyKinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (aSchema, aCls, aCid) in aspectClasses)
            {
                var apResult = await rpcSvc.QueryRowsAsync(
                    ECSqlQueryBuilder.BuildAspectPropertyMetadataQueryByClassId(aCid),
                    rawToken, ct, urlChangeset: workingUrlCs);
                if (!apResult.IsSuccess) continue;
                foreach (var row in apResult.Rows)
                {
                    var pn = row.GetValueOrDefault("PropertyName")?.ToString();
                    if (!string.IsNullOrEmpty(pn) && int.TryParse(row.GetValueOrDefault("PropertyKind")?.ToString(), out var kind))
                    { aspectPropertyMap[pn] = (aSchema, aCls); aspectPropertyKinds[pn] = kind; }
                }
            }

            // Separate mapped prop names: element-level vs aspect-level
            var elementPropNames = new List<string>();
            var aspectPropertiesByClass = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var propName in allPropNames)
            {
                var lookupName = propName.Contains('_') ? propName.Split('_')[0] : propName;
                var suffixName = propName.Contains('_') ? propName.Split('_', 2)[1] : null;
                if (aspectPropertyMap.TryGetValue(lookupName, out var ai))
                { var k = $"{ai.Schema}.{ai.ClassName}"; if (!aspectPropertiesByClass.ContainsKey(k)) aspectPropertiesByClass[k] = new(); aspectPropertiesByClass[k].Add(propName); }
                else if (propName.Contains('_') && aspectPropertyMap.TryGetValue(propName, out var ai2))
                { var k = $"{ai2.Schema}.{ai2.ClassName}"; if (!aspectPropertiesByClass.ContainsKey(k)) aspectPropertiesByClass[k] = new(); aspectPropertiesByClass[k].Add(propName); }
                else if (suffixName != null && aspectPropertyMap.TryGetValue(suffixName, out var ai3))
                { var k = $"{ai3.Schema}.{ai3.ClassName}"; if (!aspectPropertiesByClass.ContainsKey(k)) aspectPropertiesByClass[k] = new(); aspectPropertiesByClass[k].Add(propName); }
                else if (propName.Contains('_') && !propertyKinds.ContainsKey(lookupName))
                {
                    bool matched = false;
                    foreach (var (ap, aInfo) in aspectPropertyMap)
                    {
                        if (propName.EndsWith("_" + ap, StringComparison.OrdinalIgnoreCase) ||
                            propName.StartsWith(ap + "_", StringComparison.OrdinalIgnoreCase) ||
                            propName.Equals(ap, StringComparison.OrdinalIgnoreCase))
                        { var k = $"{aInfo.Schema}.{aInfo.ClassName}"; if (!aspectPropertiesByClass.ContainsKey(k)) aspectPropertiesByClass[k] = new(); aspectPropertiesByClass[k].Add(propName); matched = true; break; }
                    }
                    if (!matched) elementPropNames.Add(propName);
                }
                else
                    elementPropNames.Add(propName);
            }

            stagingContexts[segCn] = (segment, sub, maps, lookup, elementPropNames, aspectPropertiesByClass, aspectPropertyKinds, schema);
        }

        using var coordConverter = new IModelApiClient(
            envConfig, new TokenManager(rawToken), iModelId, iTwinId, changesetId);

        int totalQueried = 0, stagedCount = 0, geomStagedCount = 0;
        var geomSourceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["point\u2192origin"] = 0,
            ["geom"] = 0,
            ["brep+geom"] = 0,
            ["brep\u2192bbox"] = 0,
            ["brep\u2192point"] = 0,
            ["bbox_fallback"] = 0,
            ["skipped"] = 0,
        };
        var invCulture = System.Globalization.CultureInfo.InvariantCulture;

        // Initialize PostGIS SFCGAL extension for polygon → medial-axis conversion
        var (sfcgalInstalled, sfcgalFunc) = await coreDb.EnsureSfcgalAsync();
        if (!sfcgalInstalled)
            Console.WriteLine("  [WARNING] PostGIS SFCGAL not available — polygon spine extraction may fail");

        //  Per-class processing loop 
        foreach (var (className, ctx) in stagingContexts)
        {
            // Skip if class filter is specified and doesn't match
            if (!string.IsNullOrEmpty(classFilter))
            {
                // Support partial matching: e.g., "Deck" matches "Deck", "RoadDeck", "DeckElement"
                if (!className.Contains(classFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            Console.WriteLine($"\n");
            Console.WriteLine($"  {ctx.Schema}.{className}");
            Console.WriteLine($"  ARS: {ctx.Segment.DisplayLabel}    {ctx.Mappings.Count} mapped properties");
            Console.WriteLine($"");

            //  STEP 2: queryRows  element IDs 
            Console.WriteLine($"[STEP 2] queryRows  element IDs for '{className}' (limit {limit})");
            var idSql = $"SELECT e.ECInstanceId FROM BisCore.GeometricElement3d e " +
                           $"WHERE ec_classname(e.ECClassId,'c') = '{className}' LIMIT {limit}";
            var idResult = await rpcSvc.QueryRowsAsync(idSql, rawToken, ct, urlChangeset: workingUrlCs);

            if (!idResult.IsSuccess)
            { Console.WriteLine($"  \u2717 queryRows failed \u2014 status={idResult.Status} {idResult.ErrorMessage}"); continue; }

            var elementIds = idResult.Rows
                .Select(r => r.GetValueOrDefault("ECInstanceId")?.ToString())
                .Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).ToList();
            Console.WriteLine($"  \u2713 {elementIds.Count} element(s)");
            totalQueried += elementIds.Count;
            if (elementIds.Count == 0) continue;

            //  STEP 3: loadElementProps  element-level props + geometry (parallel, limit 5 concurrent RPC calls)
            Console.WriteLine($"[STEP 3] loadElementProps (wantGeometry:true) \u2014 {elementIds.Count} element(s) [parallel]");
            var elemResults = new Dictionary<string, RpcIModelElement>(StringComparer.OrdinalIgnoreCase);
            var sem = new System.Threading.SemaphoreSlim(5);
            var loadTasks = elementIds.Select(async elemId =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var elem = await rpcSvc.LoadElementGeometryAsync(
                        elemId, rawToken, ct,
                        urlChangeset: workingUrlCs,
                        extractProps: ctx.ElementPropNames,
                        wantGeometry: geometryMode == "2d-footprint");
                    return (elemId, elem);
                }
                finally { sem.Release(); }
            }).ToList();

            var loadResults = await Task.WhenAll(loadTasks);
            foreach (var (elemId, elem) in loadResults)
            {
                if (elem is null) continue;
                elemResults[elemId] = elem;
                var srcKey = elem.GeometrySource switch
                {
                    "point\u2192origin" => "point\u2192origin",
                    "geom" => "geom",
                    "brep+geom" => "brep+geom",
                    "brep\u2192bbox" => "brep\u2192bbox",
                    "brep\u2192point" => "brep\u2192point",
                    _ => elem.IModelCoordinates.Count == 0 ? "skipped" : "bbox_fallback"
                };
                geomSourceCounts[srcKey] = geomSourceCounts.GetValueOrDefault(srcKey, 0) + 1;
            }
            Console.WriteLine($"  \u2713 {elemResults.Count}/{elementIds.Count} loaded (parallel)");

            //  STEP 4: queryRows  aspect-level properties 
            var aspectData = new Dictionary<string, Dictionary<string, string?>>(StringComparer.OrdinalIgnoreCase);

            if (ctx.AspectPropertiesByClass.Count > 0)
            {
                Console.WriteLine($"[STEP 4] queryRows aspect props ({ctx.AspectPropertiesByClass.Count} aspect class(es))");
                foreach (var (aspectFull, aspectPropNames) in ctx.AspectPropertiesByClass)
                {
                    var aParts = aspectFull.Split('.');
                    var aSchema = aParts[0]; var aCls = aParts[1];

                    var (aspectSql, _) = ECSqlQueryBuilder.BuildAspectQuery(
                        aSchema, aCls, aspectPropNames, ctx.AspectPropertyKinds,
                        limit * 2, ctx.Schema, className);

                    var aResult = await rpcSvc.QueryRowsAsync(aspectSql, rawToken, ct, urlChangeset: workingUrlCs);
                    if (!aResult.IsSuccess)
                    { Console.WriteLine($"  [{aspectFull}] \u2717 {aResult.ErrorMessage}"); continue; }

                    foreach (var row in aResult.Rows)
                    {
                        var eid = row.GetValueOrDefault("elementId")?.ToString();
                        if (string.IsNullOrEmpty(eid)) continue;
                        if (!aspectData.TryGetValue(eid, out var pd))
                        { pd = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase); aspectData[eid] = pd; }
                        foreach (var pn in aspectPropNames)
                            if (row.TryGetValue(pn, out var v)) pd[pn] = v?.ToString();
                    }
                    Console.WriteLine($"  [{aspectFull}] \u2713 {aResult.Rows.Count} row(s)");
                }
            }
            else
                Console.WriteLine($"[STEP 4] No aspect classes for '{className}' \u2014 skipped");

            //  STEP 5: Stage properties + geometry to DB 
            Console.WriteLine($"[STEP 5] Staging {elemResults.Count} feature(s)...");

            if (ctx.Submission == null)
            { Console.WriteLine($"  [SKIP] No feature type submission \u2014 nothing staged"); continue; }

            // Batch coordinate conversion: collect all iModel coords once, convert in one call.
            // POINT mode contributes a single coordinate per element (placement origin);
            // 2D-FOOTPRINT mode contributes every decoded footprint coordinate.
            var coordsBatch = new List<(string ElemId, int PointIdx, double X, double Y, double Z)>();
            var elemCoordIndexes = new Dictionary<string, (int StartIdx, int Count)>(StringComparer.OrdinalIgnoreCase);
            int batchIdx = 0;

            List<double[]> GeometrySourceCoords(RpcIModelElement e) =>
                geometryMode == "point"
                    ? (e.OriginPoint is { } o ? new List<double[]> { o } : new List<double[]>())
                    : e.IModelCoordinates;

            foreach (var (elemId, elem) in elemResults)
            {
                var srcCoords = GeometrySourceCoords(elem);
                if (srcCoords.Count == 0) continue;
                int startIdx = batchIdx;
                foreach (var coord in srcCoords)
                {
                    coordsBatch.Add((elemId, batchIdx - startIdx, coord[0], coord[1], 0.0));
                    batchIdx++;
                }
                elemCoordIndexes[elemId] = (startIdx, batchIdx - startIdx);
            }

            var wgs84Batch = coordsBatch.Count > 0
                ? await coordConverter.ConvertBatchToWgs84Async(
                    coordsBatch.Select(c => (X: c.X, Y: c.Y, Z: c.Z)).ToList(), ct)
                : new List<(double Lon, double Lat)?>();

            var convertedCoords = new Dictionary<string, List<(double Lon, double Lat)>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < coordsBatch.Count; i++)
            {
                var (elemId, _, _, _, _) = coordsBatch[i];
                if (!convertedCoords.ContainsKey(elemId)) convertedCoords[elemId] = new();
                if (wgs84Batch[i].HasValue) convertedCoords[elemId].Add(wgs84Batch[i]!.Value);
            }

            foreach (var (elementId, elem) in elemResults)
            {
                var featureId = await coreDb.InsertStagingFeatureAsync(
                    iTwinGuid, ctx.Submission.Id, ctx.Submission.BucketId);
                stagedCount++;

                // ─── TESTING: dump the RAW iModel element geometry (no conversion) ───
                // One JSON file per element containing the original loadElementProps payload
                // exactly as returned by iModel (geometry stream + placement + bbox).
                // Only meaningful in 2D-FOOTPRINT mode — POINT mode never requests the stream.
                if (geometryMode == "2d-footprint" && !string.IsNullOrEmpty(elem.RawElementJson))
                {
                    try
                    {
                        var safeClass = string.Join("_", className.Split(Path.GetInvalidFileNameChars()));
                        var safeId = string.Join("_", elementId.Split(Path.GetInvalidFileNameChars()));
                        var rawDir = Path.Combine(Directory.GetCurrentDirectory(), "raw-geometry", safeClass);
                        Directory.CreateDirectory(rawDir);
                        await File.WriteAllTextAsync(Path.Combine(rawDir, $"{safeId}.json"), elem.RawElementJson, ct);
                    }
                    catch (Exception exDump)
                    {
                        Console.WriteLine($"  [WARN] Could not write raw geometry JSON for {elementId}: {exDump.Message}");
                    }
                }

                aspectData.TryGetValue(elementId, out var aspectProps);

                // Stage mapped properties: element-level (loadElementProps) + aspect-level (queryRows)
                foreach (var mapping in ctx.Mappings)
                {
                    var srcName = ctx.PropLookup.GetValueOrDefault(mapping.DataSegmentPropertyId, "");
                    string? srcVal = null;
                    if (!string.IsNullOrEmpty(srcName))
                    {
                        if (!elem.Properties.TryGetValue(srcName, out srcVal) || srcVal == null)
                            aspectProps?.TryGetValue(srcName, out srcVal);
                    }

                    var finalVal = srcVal;
                    if (string.IsNullOrEmpty(finalVal) && !string.IsNullOrEmpty(mapping.DefaultValue))
                        finalVal = mapping.DefaultValue;
                    if (string.IsNullOrEmpty(finalVal) && mapping.UseCurrentDate)
                        finalVal = DateTime.UtcNow.ToString("O");

                    await coreDb.InsertStagingFeaturePropertyAsync(
                        iTwinGuid, featureId, mapping.TargetPropertyId,
                        ctx.Submission.BucketId, srcVal, finalVal);
                }

                // Stage geometry using pre-converted batch coordinates
                if (convertedCoords.TryGetValue(elementId, out var validPts) && validPts.Count > 0)
                {
                    string wkt, geomType;
                    bool isLinear = ElementGeometryExtractor.IsLinear(elem.GeometryTypes, elem.GeometrySource);
                    Console.WriteLine($"  Geometry source       : {elem.GeometrySource}");

                    if (geometryMode == "point")
                    {
                        // POINT mode: stage the geolocated placement origin as a POINT.
                        wkt = $"POINT({validPts[0].Lon.ToString("F8", invCulture)} {validPts[0].Lat.ToString("F8", invCulture)})";
                        geomType = "POINT";
                    }
                    else if (validPts.Count == 1)
                    {
                        wkt = $"POINT({validPts[0].Lon.ToString("F8", invCulture)} {validPts[0].Lat.ToString("F8", invCulture)})";
                        geomType = "POINT";
                    }
                    else if (isLinear)
                    {
                        // LINEAR geometry (lineString / lineSegment / arc / path).
                        // Preserve disconnected segments as MULTILINESTRING instead of merging
                        // them into one connected LINESTRING (which made alignments appear joined).
                        // SegmentPointCounts records how many points belong to each original segment.
                        var segCounts = elem.SegmentPointCounts;
                        bool canSplit = segCounts.Count > 1 && segCounts.Sum() == validPts.Count;

                        if (canSplit)
                        {
                            // Build one LINESTRING part per original segment, preserving gaps
                            var lineParts = new List<string>();
                            int offset = 0;
                            foreach (var cnt in segCounts)
                            {
                                if (cnt >= 2)
                                {
                                    var segCoords = validPts
                                        .Skip(offset).Take(cnt)
                                        .Select(p => $"{p.Lon.ToString("F8", invCulture)} {p.Lat.ToString("F8", invCulture)}");
                                    lineParts.Add($"({string.Join(", ", segCoords)})");
                                }
                                offset += cnt;
                            }

                            if (lineParts.Count > 1)
                            {
                                wkt = $"MULTILINESTRING({string.Join(", ", lineParts)})";
                                geomType = "LINE";
                                Console.WriteLine($"  [MULTI] {lineParts.Count} separate segment(s) preserved (MULTILINESTRING)");
                            }
                            else if (lineParts.Count == 1)
                            {
                                wkt = $"LINESTRING{lineParts[0]}";
                                geomType = "LINE";
                            }
                            else
                            {
                                // No segment had 2+ points — nothing valid to stage
                                continue;
                            }
                        }
                        else
                        {
                            // Single segment (or counts unavailable) — one connected LINESTRING
                            var coords2 = validPts
                                .Select(p => $"{p.Lon.ToString("F8", invCulture)} {p.Lat.ToString("F8", invCulture)}");
                            wkt = $"LINESTRING({string.Join(", ", coords2)})";
                            geomType = "LINE";
                        }
                    }
                    else
                    {
                        // ─── TESTING MODE: stage the RAW iModel polygon footprint as-is ───
                        // All geometry "conversion" (bbox → centerline, polygon → medial-axis → spine)
                        // is commented out below so the unprocessed iModel shape can be inspected
                        // directly on the map. Re-enable the block to restore centerline extraction.
                        if (validPts.Count >= 3)
                        {
                            var ring = validPts
                                .Select(p => $"{p.Lon.ToString("F8", invCulture)} {p.Lat.ToString("F8", invCulture)}")
                                .ToList();
                            if (ring[0] != ring[^1]) ring.Add(ring[0]);  // close the ring
                            wkt = $"POLYGON(({string.Join(", ", ring)}))";
                            geomType = "POLYGON";
                            Console.WriteLine($"  [RAW] Polygon staged as-is ({validPts.Count} pts) — conversion disabled");
                        }
                        else
                        {
                            // Fewer than 3 points and not flagged linear — stage a raw LINESTRING
                            var coords2 = validPts
                                .Select(p => $"{p.Lon.ToString("F8", invCulture)} {p.Lat.ToString("F8", invCulture)}");
                            wkt = $"LINESTRING({string.Join(", ", coords2)})";
                            geomType = "LINE";
                            Console.WriteLine($"  [RAW] Raw linestring staged as-is — conversion disabled");
                        }

                        /* ═══════ ORIGINAL GEOMETRY CONVERSION — DISABLED FOR TESTING ═══════
                        // POLYGON geometry - for bbox-derived polygons, calculate centerline directly
                        // For other polygons, use medial axis extraction
                        
                        // For bbox-derived polygons (typically 4 points), calculate centerline directly
                        // This is much simpler and more stable than medial axis extraction
                        if (elem.GeometrySource == "brep→bbox" && validPts.Count == 4)
                        {
                            // Normalize to axis-aligned bounding box in WGS84
                            double minLon = validPts.Min(p => p.Lon);
                            double maxLon = validPts.Max(p => p.Lon);
                            double minLat = validPts.Min(p => p.Lat);
                            double maxLat = validPts.Max(p => p.Lat);
                            
                            double centerLon = (minLon + maxLon) / 2.0;
                            double centerLat = (minLat + maxLat) / 2.0;
                            
                            double lonSpan = maxLon - minLon;
                            double latSpan = maxLat - minLat;
                            
                            // Determine if bbox is wider or taller
                            // Create centerline along the longer dimension
                            string spineWkt;
                            double spineLengthKm;
                            
                            if (lonSpan >= latSpan)
                            {
                                // Wider than tall - centerline runs E-W
                                spineWkt = $"LINESTRING({minLon.ToString("F8", invCulture)} {centerLat.ToString("F8", invCulture)}, {maxLon.ToString("F8", invCulture)} {centerLat.ToString("F8", invCulture)})";
                                // Calculate geodetic distance
                                spineLengthKm = CalculateGeodesticDistance(minLon, centerLat, maxLon, centerLat);
                            }
                            else
                            {
                                // Taller than wide - centerline runs N-S
                                spineWkt = $"LINESTRING({centerLon.ToString("F8", invCulture)} {minLat.ToString("F8", invCulture)}, {centerLon.ToString("F8", invCulture)} {maxLat.ToString("F8", invCulture)})";
                                // Calculate geodetic distance
                                spineLengthKm = CalculateGeodesticDistance(centerLon, minLat, centerLon, maxLat);
                            }
                            
                            Console.WriteLine($"  [BBOX] Centerline calculation (axis-aligned bbox)");
                            Console.WriteLine($"  Spine length           : {spineLengthKm:F2} km");
                            Console.WriteLine($"  Spine WKT              : {spineWkt}");
                            
                            wkt = spineWkt;
                            geomType = "LINE";
                        }
                        else
                        {
                            // Other polygon types - use original medial axis pipeline
                            List<(double Lon, double Lat)> polyPts = validPts;
                            if (validPts.Count >= 3)
                            {
                                var ring = polyPts
                                    .Select(p => $"{p.Lon.ToString("F8", invCulture)} {p.Lat.ToString("F8", invCulture)}")
                                    .ToList();
                                ring.Add(ring[0]);  // close the ring
                                var polygonWkt = $"POLYGON(({string.Join(", ", ring)}))";
                                Console.WriteLine($"  Polygon WKT            : {polygonWkt}");
                                
                                try
                                {
                                    // Step 1: Compute medial axis via PostGIS SFCGAL function
                                    var medialAxisWkt = await coreDb.ComputeMedialAxisFromWktAsync(
                                        polygonWkt, sfcgalFunc, fromSrid: 4326);
                                    
                                    // Step 2: MULTILINESTRING (medial axis) → BFS spine (no pruning — elements are metres-scale)
                                    var (spineSummary, spineWkt2) = LinestringSpineExtractor.ExtractSpineFromMultilineWkt(
                                        medialAxisWkt, srid: 4326, keyPrecision: 8,
                                        pruneMinLength: 0, simplifyTolerance: 0);

                                    if (string.IsNullOrEmpty(spineWkt2))
                                    {
                                        // Spine extraction failed (degenerate geometry) — skip staging
                                        continue;
                                    }

                                    // Check if spine is degenerate (zero-length) — extract first point and use as POINT geometry
                                    if (spineSummary.Contains("0.00 km") || spineSummary.Contains("0.0 km"))
                                    {
                                        // Extract first coordinate from LINESTRING((lon lat, lon lat))
                                        var match = System.Text.RegularExpressions.Regex.Match(spineWkt2, @"LINESTRING\s*\(\s*([\d.\-]+)\s+([\d.\-]+)");
                                        if (match.Success && double.TryParse(match.Groups[1].Value, out var pointLon) &&
                                            double.TryParse(match.Groups[2].Value, out var pointLat))
                                        {
                                            wkt = $"POINT({pointLon.ToString("F8", invCulture)} {pointLat.ToString("F8", invCulture)})";
                                            geomType = "POINT";
                                        }
                                        else
                                        {
                                            // Could not extract point - skip
                                            continue;
                                        }
                                    }
                                    else
                                    {
                                        wkt = spineWkt2;
                                        geomType = "LINE";
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Console.WriteLine($"  [ERROR] Medial axis extraction failed: {ex.Message}");
                                    continue;
                                }
                            }
                            else
                            {
                                // Invalid polygon - skip
                                continue;
                            }
                        }
                        ═══════════════════════════════════════════════════════════════════ */
                    }

                    await coreDb.InsertStagingFeatureGeometryAsync(
                        iTwinGuid, featureId, ctx.Submission.BucketId, geomType, wkt);
                    geomStagedCount++;
                }
            }
            Console.WriteLine($"  \u2713 {elemResults.Count} feature(s) staged for '{className}'");
        }

        //  Summary 
        Console.WriteLine("\n");
        Console.WriteLine("                     Summary                        ");
        Console.WriteLine("");
        Console.WriteLine($"  RPC mode              : {workingMode}");
        Console.WriteLine($"  URL changeset         : {(string.IsNullOrEmpty(workingUrlCs) ? "(latest)" : workingUrlCs)}");
        Console.WriteLine($"  Changeset index       : {changesetIndex}");
        Console.WriteLine($"  Mapped classes        : {allMappedClassNames.Count}");
        Console.WriteLine($"  Elements queried      : {totalQueried}");
        Console.WriteLine($"  Geometry mode         : {geometryMode}");
        Console.WriteLine($"  Geometry breakdown    :");
        Console.WriteLine($"    point\u2192origin       : {geomSourceCounts["point\u2192origin"]}");
        Console.WriteLine($"    geom (stream)       : {geomSourceCounts["geom"]}");
        Console.WriteLine($"    brep+geom           : {geomSourceCounts["brep+geom"]}");
        Console.WriteLine($"    brep\u2192bbox          : {geomSourceCounts["brep\u2192bbox"]}");
        Console.WriteLine($"    brep\u2192point         : {geomSourceCounts["brep\u2192point"]}");
        Console.WriteLine($"    bbox_fallback       : {geomSourceCounts["bbox_fallback"]}");
        Console.WriteLine($"    skipped (no data)   : {geomSourceCounts["skipped"]}");
        Console.WriteLine($"  Features staged to DB : {stagedCount}");
        Console.WriteLine($"  Geometries staged     : {geomStagedCount}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"\n[FATAL] Unhandled exception: {ex.Message}");
        Console.WriteLine(ex.StackTrace);
        context.ExitCode = 1;
    }
});

return await rootCommand.InvokeAsync(args);

// ─── Helper: normalize the --geometry-mode / Defaults:GeometryMode value ───
// Accepts a few friendly spellings; anything unrecognised (including null) → "point".
static string NormalizeGeometryMode(string? raw)
{
    var v = (raw ?? "").Trim().ToLowerInvariant();
    return v is "2d-footprint" or "2dfootprint" or "footprint" or "2d"
        ? "2d-footprint"
        : "point";
}

// ─── Helper method: Calculate geodetic distance using Haversine formula ───
// NOTE: Temporarily unused while geometry conversion is disabled for testing.
// Kept intact (warning suppressed) so it's ready when the conversion block is re-enabled.
#pragma warning disable CS8321 // Local function is declared but never used
static double CalculateGeodesticDistance(double lon1, double lat1, double lon2, double lat2)
{
    const double EarthRadiusKm = 6371.0;
    const double DegreesToRadians = Math.PI / 180.0;

    double dLon = (lon2 - lon1) * DegreesToRadians;
    double dLat = (lat2 - lat1) * DegreesToRadians;

    double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
               Math.Cos(lat1 * DegreesToRadians) * Math.Cos(lat2 * DegreesToRadians) *
               Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
    double c = 2 * Math.Asin(Math.Sqrt(a));
    return EarthRadiusKm * c;
}
#pragma warning restore CS8321