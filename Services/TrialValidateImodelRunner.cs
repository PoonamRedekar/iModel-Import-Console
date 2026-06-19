using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using iModelImportConsole.Auth;
using iModelImportConsole.Config;

namespace iModelImportConsole.Services;

/// <summary>
/// VALIDATION path (invoked with <c>trial-validate-imodel</c> as the first CLI arg).
///
/// Proves the "iModel geometry → single centerline → staging" approach generalises to a DIFFERENT
/// iModel than the one in <c>appsettings:Defaults</c>, WITHOUT touching the real mapping/staging
/// workflow. Everything here is deliberately self-contained and isolated:
///
///   • A different iModel is targeted (the CoffsHarbour1007 QA iModel by default — overridable via
///     <c>--itwin</c> / <c>--imodel</c>), resolved by the geometry service which keeps its own
///     checkpoint cache; the service's default (warm) iModel is left untouched.
///   • The deck-like ECClass is DISCOVERED at runtime via <c>POST /classes</c> (no Core DB lookup),
///     because the class name differs between iModels (e.g. <c>Deck__x005C__Deck</c>).
///   • NO mapping classes are read from Core DB and NO element properties are staged — geometry only.
///   • Derived geometry is written to a STANDALONE test table (default
///     <c>staging_import_testimodel_geometries</c>, which has NO <c>feature_id</c> column), via
///     <see cref="CoreDbService.InsertTestImodelGeometryAsync"/> — the real staging tables are never
///     written to.
///
/// Pipeline per element (identical maths to the production path, so the validation is meaningful):
///   1. Ask the local iTwin.js geometry service for the COMPLETE tessellated mesh (B-Reps faceted by
///      the native kernel → indexedMesh.point[]).
///   2. Convert mesh vertices (iModel world coords — UTM here) → WGS84 via the platform coord API.
///   3. Derive geometry: concave hull → medial axis (SFCGAL) → BFS longest-path spine.
///   4. Stage it: spine as a LINE; if no spine forms, the concave hull as a POLYGON fallback.
///   Elements with no mesh but stored line graphics (alignment baselines) stage the authored line.
///
/// Usage:
///   dotnet run -- trial-validate-imodel                       # discover deck class, stage LINE/POLY
///   dotnet run -- trial-validate-imodel --dry-run             # compute only, no insert
///   dotnet run -- trial-validate-imodel --limit 25            # cap elements (faster)
///   dotnet run -- trial-validate-imodel --contains bridge     # match a different class keyword
///   dotnet run -- trial-validate-imodel --class Deck__x005C__Deck   # force an exact class
///   dotnet run -- trial-validate-imodel --itwin <guid> --imodel <guid>   # a different iModel
/// </summary>
public static class TrialValidateImodelRunner
{
  private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

  // ── Default validation target: the CoffsHarbour1007 QA iModel ──────────────
  // (overridable with --itwin / --imodel). Kept here, NOT in appsettings, so the
  // production Defaults remain the real workflow's single source of truth.
  private const string DefaultITwinId = "17654c59-c449-4634-9cb5-7b475168c89a";
  private const string DefaultIModelId = "c2f67d18-b760-4a7b-b383-b6d00fb77183";

  public static async Task<int> RunAsync(string[] args)
  {
    // ── Parse minimal flags ─────────────────────────────────────────────
    var opt = ParseArgs(args);
    var env = opt.GetValueOrDefault("env", "qa");
    var iTwinId = opt.GetValueOrDefault("itwin", DefaultITwinId);
    var iModelId = opt.GetValueOrDefault("imodel", DefaultIModelId);
    var serviceUrl = opt.GetValueOrDefault("service-url", "http://localhost:3001");
    var contains = opt.GetValueOrDefault("contains", "deck"); // substring used to find the class
    var classOverride = opt.GetValueOrDefault("class");       // null = auto-discover by 'contains'
    var table = opt.GetValueOrDefault("table", "staging_import_testimodel_geometries");
    int limit = int.TryParse(opt.GetValueOrDefault("limit", "200"), NumberStyles.Integer, Inv, out var l) ? l : 200;
    double tol = double.TryParse(opt.GetValueOrDefault("tol", "0.05"), NumberStyles.Float, Inv, out var t) ? t : 0.05;
    short bucket = short.TryParse(opt.GetValueOrDefault("bucket", "1"), NumberStyles.Integer, Inv, out var b) ? b : (short)1;
    bool dryRun = opt.ContainsKey("dry-run");
    bool verifyOnly = opt.ContainsKey("verify");
    bool clear = opt.ContainsKey("clear");

    var ct = CancellationToken.None;

    // ── Load config (same pattern as Program.cs / TrialCenterlineRunner) ─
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
      return 1;
    }

    var dbConfig = new DatabaseConfig();
    config.GetSection("Database").Bind(dbConfig);

    var iTwinGuid = Guid.Parse(iTwinId);

    Console.WriteLine();
    Console.WriteLine("   VALIDATE  other-iModel geometry → centerline → TEST staging table   ");
    Console.WriteLine();
    Console.WriteLine($"  Environment : {env.ToUpper()}");
    Console.WriteLine($"  Service     : {serviceUrl}");
    Console.WriteLine($"  iTwinId     : {iTwinId}");
    Console.WriteLine($"  iModelId    : {iModelId}");
    Console.WriteLine($"  Class match : {(classOverride is null ? $"auto (contains '{contains}')" : classOverride)}");
    Console.WriteLine($"  Test table  : {table}   (bucket_id={bucket}, NO feature_id)");
    Console.WriteLine($"  Limit / tol : {limit} element(s) / {tol.ToString(Inv)} m chord");
    Console.WriteLine($"  Mode        : {(verifyOnly ? "VERIFY (read test table only)" : dryRun ? "DRY-RUN (compute only, no insert)" : "STAGE (insert LINE/POLYGON rows)")}{(clear && !verifyOnly && !dryRun ? "  +CLEAR (delete this iTwin's rows first)" : "")}");
    Console.WriteLine();

    // ── VERIFY-ONLY fast path: just read the test table back (no service needed) ──
    if (verifyOnly)
    {
      var coreDbV = new CoreDbService(dbConfig);
      await PrintTableSummaryAsync(coreDbV, iTwinGuid, iTwinId, table);
      return 0;
    }

    try
    {
      // ── Geometry service reachable? ─────────────────────────────────
      using var geomClient = new ITwinGeometryClient(serviceUrl);
      if (!await geomClient.IsHealthyAsync(ct))
      {
        Console.WriteLine($"[ERROR] Geometry service not reachable at {serviceUrl}.");
        Console.WriteLine("        Start it first:  cd itwinjs-geometry-extractor ; npm run serve");
        return 1;
      }
      Console.WriteLine("[INFO] Geometry service is healthy.");

      // ── Target the OTHER iModel; service resolves + caches its checkpoint ──
      var target = new ImodelTarget(iTwinId, iModelId); // changeset null → service resolves latest

      // ── Discover the deck-like ECClass in THIS iModel ───────────────
      // The class name differs per iModel, so never assume it — ask the service.
      Console.WriteLine($"[INFO] Discovering classes containing '{contains}' in the target iModel...");
      ClassesResponse classes;
      try
      {
        classes = await geomClient.GetClassesAsync(contains, target, ct);
      }
      catch (Exception ex)
      {
        Console.WriteLine($"[ERROR] /classes failed: {ex.Message}");
        Console.WriteLine("        (If this is a fresh iModel, ensure the app's client is a member of the iTwin.)");
        return 1;
      }

      // Pin the resolved changeset so geometry extraction AND coordinate conversion
      // operate on the EXACT same version of the iModel.
      var changesetId = classes.Changeset;
      target.ChangesetId = changesetId;
      Console.WriteLine($"[INFO] Resolved changeset: {changesetId}");

      // Pick the class: explicit override, else the highest-count match for 'contains'.
      string? deckClass = classOverride;
      if (deckClass is null)
      {
        if (classes.Classes.Count == 0)
        {
          Console.WriteLine($"[ERROR] No GeometricElement3d class contains '{contains}' in this iModel.");
          if (classes.Count > 0)
            Console.WriteLine($"        ({classes.Count} class(es) exist overall — try a different --contains.)");
          return 1;
        }
        Console.WriteLine($"[INFO] {classes.Classes.Count} matching class(es):");
        foreach (var c in classes.Classes)
          Console.WriteLine($"          {c.ClassName}  (count={c.Count})");
        deckClass = classes.Classes[0].ClassName; // already sorted desc by count
      }
      Console.WriteLine($"[INFO] Using class: {deckClass}");

      // ── Authenticate + coordinate converter for the TARGET iModel ───
      // NOTE: built with the target iModel/iTwin/changeset, NOT appsettings Defaults.
      Console.WriteLine("[INFO] Authenticating...");
      var (rawToken, _) = await TokenManager.AcquireClientCredentialsTokenAsync(envConfig, ct);
      using var coordConverter = new IModelApiClient(
          envConfig, new TokenManager(rawToken), iModelId, iTwinId, changesetId);

      var coreDb = new CoreDbService(dbConfig);

      // ── SFCGAL (medial-axis function) ───────────────────────────────
      var (sfcInstalled, sfcFunc) = await coreDb.EnsureSfcgalAsync();
      if (!sfcInstalled)
      {
        Console.WriteLine("[ERROR] PostGIS SFCGAL not available — cannot compute medial axis.");
        return 1;
      }
      Console.WriteLine($"[INFO] SFCGAL ready  function={sfcFunc}");

      // ── Optional: clear this iTwin's existing test rows so re-runs REPLACE, not append ──
      if (clear && !dryRun)
      {
        var removed = await coreDb.ClearTestImodelGeometriesAsync(iTwinGuid, table);
        Console.WriteLine($"[INFO] --clear: removed {removed} existing row(s) for this iTwin from {table}.");
      }

      // ── Fetch geometry for the chosen class ─────────────────────────
      Console.WriteLine($"[INFO] Fetching geometry for {deckClass} (limit {limit})...");
      GeometryResponse geom;
      try
      {
        geom = await geomClient.GetGeometryByClassAsync(deckClass, target, limit, tol, ct);
      }
      catch (Exception ex)
      {
        Console.WriteLine($"[ERROR] geometry service: {ex.Message}");
        return 1;
      }
      Console.WriteLine($"[INFO] returned {geom.Count} element(s) in {geom.ElapsedMs} ms.\n");

      // ── Per-element processing ──────────────────────────────────────
      int withGeom = 0, spineLines = 0, storedLines = 0, polys = 0, failed = 0, empty = 0;
      bool gcsWarned = false;

      foreach (var el in geom.Elements)
      {
        try
        {
          var meshPts = ExtractMeshPoints(el);

          if (meshPts.Count > 0)
          {
            // ── Solid/surface element → derive a centerline from the mesh ──
            withGeom++;

            var converted = await coordConverter.ConvertBatchToWgs84Async(meshPts, ct);
            var wgs = new List<(double Lon, double Lat)>(converted.Count);
            foreach (var c in converted)
              if (c.HasValue) wgs.Add((c.Value.Longitude, c.Value.Latitude));

            if (wgs.Count < 3)
            {
              failed++;
              if (!gcsWarned)
              {
                Console.WriteLine("   [warn] points not georeferenced (iModel GCS missing?) — cannot stage in WGS84");
                gcsWarned = true;
              }
              continue;
            }

            var (hullWkt, spineWkt, _) =
                await coreDb.ComputeSpineFromPointCloudAsync(
                    wgs, sfcFunc, pruneMinLength: 0, pruneTines: true);

            if (!string.IsNullOrEmpty(spineWkt))
            {
              if (!dryRun)
                await coreDb.InsertTestImodelGeometryAsync(
                    iTwinGuid, "LINE", spineWkt!, bucket, deckClass, el.ElementId, table);
              spineLines++;
              Console.WriteLine($"   [LINE ] {el.ElementId}  (mesh pts={meshPts.Count})");
            }
            else if (!string.IsNullOrEmpty(hullWkt))
            {
              if (!dryRun)
                await coreDb.InsertTestImodelGeometryAsync(
                    iTwinGuid, "POLYGON", hullWkt!, bucket, deckClass, el.ElementId, table);
              polys++;
              Console.WriteLine($"   [POLY ] {el.ElementId}  (no spine — hull fallback)");
            }
            else failed++;
          }
          else
          {
            // ── No mesh → use STORED line graphics directly (alignments, breaklines) ──
            // An element can pack MANY disconnected breaklines into one line set, so keep
            // EVERY connected component (not just the longest) and stage them together as a
            // MULTILINESTRING — otherwise lines go missing / look misplaced on the map.
            var components = ExtractAllLineComponents(el);
            if (components.Count == 0) { empty++; continue; } // empty placeholder
            withGeom++;

            // Convert ALL vertices in ONE batch, remembering each component's span.
            var flat = new List<(double X, double Y, double Z)>();
            var spans = new List<(int Start, int Len)>(components.Count);
            foreach (var comp in components) { spans.Add((flat.Count, comp.Count)); flat.AddRange(comp); }

            var converted = await coordConverter.ConvertBatchToWgs84Async(flat, ct);

            // Rebuild each component in WGS84, SPLITTING at any failed vertex so a dropped
            // point breaks the line into parts instead of shortcutting across a gap.
            var parts = new List<List<(double Lon, double Lat)>>();
            foreach (var (start, len) in spans)
            {
              var run = new List<(double Lon, double Lat)>();
              for (int i = start; i < start + len && i < converted.Count; i++)
              {
                var c = converted[i];
                if (c.HasValue) run.Add((c.Value.Longitude, c.Value.Latitude));
                else { if (run.Count >= 2) parts.Add(run); run = new List<(double Lon, double Lat)>(); }
              }
              if (run.Count >= 2) parts.Add(run);
            }

            var wkt = BuildMultiLineStringWkt(parts);
            if (wkt is null)
            {
              failed++;
              if (!gcsWarned)
              {
                Console.WriteLine("   [warn] points not georeferenced (iModel GCS missing?) — cannot stage in WGS84");
                gcsWarned = true;
              }
              continue;
            }

            var gType = parts.Count > 1 ? "MULTILINE" : "LINE";
            if (!dryRun)
              await coreDb.InsertTestImodelGeometryAsync(
                  iTwinGuid, gType, wkt, bucket, deckClass, el.ElementId, table);
            storedLines++;
            int totalPts = parts.Sum(p => p.Count);
            Console.WriteLine($"   [sLINE] {el.ElementId}  ({parts.Count} part(s), {totalPts} pts)");
          }
        }
        catch (Exception ex)
        {
          failed++;
          Console.WriteLine($"   [warn] {el.ElementId}: {ex.Message.Split('\n')[0].Trim()}");
        }
      }

      // ── Summary ─────────────────────────────────────────────────────
      Console.WriteLine();
      Console.WriteLine("──────────────────────────── VALIDATION SUMMARY ────────────────────────────");
      Console.WriteLine($"  Class          : {deckClass}");
      Console.WriteLine($"  Returned       : {geom.Count}   (withGeom={withGeom}, emptyPlaceholders={empty})");
      Console.WriteLine($"  Derived LINE   : {spineLines}   (centerline from mesh)");
      Console.WriteLine($"  Stored  LINE   : {storedLines}   (authored line graphics)");
      Console.WriteLine($"  POLYGON        : {polys}   (hull fallback — no spine)");
      Console.WriteLine($"  Failed         : {failed}");
      int staged = spineLines + storedLines + polys;
      Console.WriteLine($"  Staged total   : {staged}{(dryRun ? "   (dry-run — nothing inserted)" : $" → {table}")}");

      if (!dryRun && staged > 0)
        await PrintTableSummaryAsync(coreDb, iTwinGuid, iTwinId, table);
      return 0;
    }
    catch (Exception ex)
    {
      Console.WriteLine($"\n[FATAL] {ex.Message}");
      Console.WriteLine(ex.StackTrace);
      return 1;
    }
  }

  // ─────────────────────────────────────────────────────────────────────────
  // Self-contained geometry helpers (duplicated from TrialCenterlineRunner so
  // this validation workflow stays fully independent of the production path).
  // ─────────────────────────────────────────────────────────────────────────

  /// <summary>Read the test table back and print a per-geometry-type sanity summary
  /// (count, average length in metres, SRID, ST_IsValid) plus a copy-paste verify query.</summary>
  private static async Task PrintTableSummaryAsync(
      CoreDbService coreDb, Guid iTwinGuid, string iTwinId, string table)
  {
    try
    {
      var rows = await coreDb.GetTestImodelGeometrySummaryAsync(iTwinGuid, table);
      int total = rows.Sum(r => r.Count);
      Console.WriteLine($"  Rows now in table for this iTwin: {total}");
      if (rows.Count > 0)
      {
        Console.WriteLine($"    {"type",-8} {"count",5} {"avg_len_m",10} {"srid",5} {"valid",5}");
        foreach (var r in rows)
        {
          var len = r.AvgLengthMeters is double d ? d.ToString("F1", Inv) : "-";
          Console.WriteLine($"    {r.GeometryType,-8} {r.Count,5} {len,10} {r.Srid,5} {r.AllValid,5}");
        }
      }
      Console.WriteLine();
      Console.WriteLine($"  Verify:  SELECT geometry_type, COUNT(*)");
      Console.WriteLine($"           FROM {table}");
      Console.WriteLine($"           WHERE itwin_id = '{iTwinId}'");
      Console.WriteLine($"           GROUP BY geometry_type;");
    }
    catch (Exception ex)
    {
      Console.WriteLine($"  [warn] could not read table summary: {ex.Message.Split('\n')[0].Trim()}");
    }
  }

  /// <summary>Flatten every polyface's <c>indexedMesh.point[]</c> into (X,Y,Z) iModel world coords.</summary>
  private static List<(double X, double Y, double Z)> ExtractMeshPoints(ElementGeometry el)
  {
    var pts = new List<(double, double, double)>();
    if (el.Meshes?.Polyfaces is null) return pts;

    foreach (var poly in el.Meshes.Polyfaces)
    {
      var im = poly.IModelJson;
      if (im.ValueKind != JsonValueKind.Object) continue;
      if (!im.TryGetProperty("indexedMesh", out var mesh) || mesh.ValueKind != JsonValueKind.Object) continue;
      if (!mesh.TryGetProperty("point", out var pointArr) || pointArr.ValueKind != JsonValueKind.Array) continue;

      foreach (var p in pointArr.EnumerateArray())
      {
        if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 3)
          pts.Add((p[0].GetDouble(), p[1].GetDouble(), p[2].GetDouble()));
      }
    }
    return pts;
  }

  /// <summary>Extract EVERY connected polyline from an element's STORED line graphics. One element
  /// can pack many disconnected breaklines into a single line set, so each set is split into
  /// connected components (union-find over the segment index pairs) and each component is ordered
  /// independently. Returns every component with ≥2 vertices, in iModel world coordinates —
  /// nothing is dropped (the previous "longest only" behaviour silently lost the rest).</summary>
  private static List<List<(double X, double Y, double Z)>> ExtractAllLineComponents(ElementGeometry el)
  {
    var result = new List<List<(double X, double Y, double Z)>>();
    if (el.Lines?.Segments is null) return result;

    foreach (var set in el.Lines.Segments)
    {
      if (set.Points is null || set.Points.Count < 6) continue; // need ≥2 points (6 doubles)
      int nPts = set.Points.Count / 3;
      (double X, double Y, double Z) Pt(int i) =>
          (set.Points[i * 3], set.Points[i * 3 + 1], set.Points[i * 3 + 2]);

      // Segment edges (index pairs); if absent, assume points are already in path order.
      var edges = new List<(int A, int B)>();
      if (set.Indices != null && set.Indices.Count >= 2)
        for (int k = 0; k + 1 < set.Indices.Count; k += 2)
          edges.Add((set.Indices[k], set.Indices[k + 1]));
      else
        for (int i = 0; i + 1 < nPts; i++)
          edges.Add((i, i + 1));

      // Union-find → group edges by connected component.
      var parent = new int[nPts];
      for (int i = 0; i < nPts; i++) parent[i] = i;
      int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
      void Union(int a, int b) { int ra = Find(a), rb = Find(b); if (ra != rb) parent[ra] = rb; }
      foreach (var (a, b) in edges)
        if (a >= 0 && a < nPts && b >= 0 && b < nPts) Union(a, b);

      var byComp = new Dictionary<int, List<(int A, int B)>>();
      foreach (var e in edges)
      {
        if (e.A < 0 || e.A >= nPts || e.B < 0 || e.B >= nPts) continue;
        int root = Find(e.A);
        if (!byComp.TryGetValue(root, out var list)) { list = new List<(int, int)>(); byComp[root] = list; }
        list.Add(e);
      }

      // Order each component independently and emit every one with ≥2 points.
      foreach (var compEdges in byComp.Values)
      {
        var ordered = ChainEdges(compEdges, nPts);
        var poly = ordered.Where(i => i >= 0 && i < nPts).Select(Pt).ToList();
        if (poly.Count >= 2) result.Add(poly);
      }
    }
    return result;
  }

  /// <summary>Order undirected segments (index pairs) into one connected path of point indices
  /// by walking from a path endpoint. Falls back to natural 0..n-1 order if there is no chain.</summary>
  private static List<int> ChainEdges(List<(int A, int B)> edges, int nPts)
  {
    var adj = new Dictionary<int, List<int>>();
    void Add(int x, int y)
    {
      if (!adj.TryGetValue(x, out var list)) { list = new List<int>(); adj[x] = list; }
      list.Add(y);
    }
    foreach (var (a, b) in edges)
    {
      if (a == b) continue;
      Add(a, b);
      Add(b, a);
    }
    if (adj.Count == 0) return Enumerable.Range(0, nPts).ToList();

    int start = adj.Where(kv => kv.Value.Count == 1)
                   .Select(kv => kv.Key)
                   .DefaultIfEmpty(adj.Keys.Min())
                   .First();

    var order = new List<int> { start };
    var usedEdges = new HashSet<(int, int)>();
    int current = start;
    while (adj.TryGetValue(current, out var neighbors))
    {
      int next = -1;
      foreach (var nb in neighbors)
      {
        var key = current < nb ? (current, nb) : (nb, current);
        if (usedEdges.Add(key)) { next = nb; break; }
      }
      if (next < 0) break;
      order.Add(next);
      current = next;
    }
    return order;
  }

  /// <summary>Dedup consecutive WGS84 vertices and format as a WKT coordinate list
  /// "lon lat, lon lat, …" — returns null if fewer than 2 distinct points remain.</summary>
  private static string? CoordList(IReadOnlyList<(double Lon, double Lat)> pts)
  {
    var coords = new List<string>(pts.Count);
    double? lastLon = null, lastLat = null;
    foreach (var (lon, lat) in pts)
    {
      if (lastLon is double pl && lastLat is double pa &&
          Math.Abs(pl - lon) < 1e-12 && Math.Abs(pa - lat) < 1e-12)
        continue;
      coords.Add($"{lon.ToString(Inv)} {lat.ToString(Inv)}");
      lastLon = lon; lastLat = lat;
    }
    return coords.Count >= 2 ? string.Join(", ", coords) : null;
  }

  /// <summary>Build a LINESTRING (single part) or MULTILINESTRING (many parts) WKT in EPSG:4326
  /// from ordered WGS84 polylines, dropping consecutive duplicates within each part and any part
  /// with fewer than 2 distinct points. Returns null if nothing valid remains.</summary>
  private static string? BuildMultiLineStringWkt(IReadOnlyList<List<(double Lon, double Lat)>> parts)
  {
    var bodies = new List<string>(parts.Count);
    foreach (var p in parts)
    {
      var cl = CoordList(p);
      if (cl != null) bodies.Add($"({cl})");
    }
    if (bodies.Count == 0) return null;
    if (bodies.Count == 1) return $"LINESTRING {bodies[0]}";
    return $"MULTILINESTRING ({string.Join(", ", bodies)})";
  }

  /// <summary>Parse <c>--key value</c> / <c>--flag</c> pairs into a dictionary (lower-cased keys).</summary>
  private static Dictionary<string, string> ParseArgs(string[] args)
  {
    var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (int i = 0; i < args.Length; i++)
    {
      if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
      var key = args[i][2..];
      if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
      {
        d[key] = args[i + 1];
        i++;
      }
      else
      {
        d[key] = "true";
      }
    }
    return d;
  }
}
