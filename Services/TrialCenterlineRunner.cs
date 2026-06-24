using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using iModelImportConsole.Auth;
using iModelImportConsole.Config;

namespace iModelImportConsole.Services;

/// <summary>
/// TRIAL path (invoked with <c>trial-centerline</c> as the first CLI arg).
///
/// Proves the end-to-end "iModel geometry → single centerline → staging" flow for EVERY mapped
/// ECClass (not just Deck), so the derived geometry for all element types can be eyeballed on a
/// map straight from the staging table — without running the full application pipeline.
///
/// For each mapped class (read from the Core DB source_definitions metadata "className"):
///   1. Ask the local iTwin.js geometry service (npm run serve) for the COMPLETE tessellated
///      mesh of up to N elements (B-Reps faceted by the native kernel → indexedMesh.point[]).
///   2. Convert mesh vertices (iModel world metres) → WGS84 via the platform coordinate API.
///   3. Derive geometry: concave hull → medial axis (SFCGAL) → BFS longest-path spine.
///   4. Stage it: the spine as a LINE; if no spine could be formed, fall back to the concave
///      hull as a POLYGON, so every element with real geometry is still visible on the map.
///
///   For elements that have NO mesh but DO carry stored line graphics (e.g. alignment baselines
///   stored as lineString/arc), the authored line is used DIRECTLY as the LINE — it already IS
///   the centerline, so no hull/medial-axis derivation is needed.
///
/// The class name passed to the service is the SHORT name from Core DB metadata (e.g.
/// "Deck__x005C__Deck"); the service resolves it across schemas via ec_classname.
///
/// Usage:
///   dotnet run -- trial-centerline                            # ALL mapped classes
///   dotnet run -- trial-centerline --limit 25                 # cap elements per class (faster)
///   dotnet run -- trial-centerline --class Deck__x005C__Deck  # one class only
///   dotnet run -- trial-centerline --dry-run                  # compute only, no insert
/// </summary>
public static class TrialCenterlineRunner
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> RunAsync(string[] args)
    {
        // ── Parse minimal flags ─────────────────────────────────────────────
        var opt = ParseArgs(args);
        var env = opt.GetValueOrDefault("env", "qa");
        var classFilter = opt.GetValueOrDefault("class"); // null/empty = ALL mapped classes
        var serviceUrl = opt.GetValueOrDefault("service-url", "http://localhost:3001");
        // Per-class cap, applied at id-resolution time (before geometry is known). Many rows are
        // empty placeholders, so keep this generous; empty elements are skipped automatically.
        int limit = int.TryParse(opt.GetValueOrDefault("limit", "200"), NumberStyles.Integer, Inv, out var l) ? l : 200;
        double tol = double.TryParse(opt.GetValueOrDefault("tol", "0.05"), NumberStyles.Float, Inv, out var t) ? t : 0.05;
        bool dryRun = opt.ContainsKey("dry-run");

        // A --class filter may be "Schema:Class" or bare "Class"; compare on the leaf name.
        string? filterLeaf = null;
        if (!string.IsNullOrEmpty(classFilter))
        {
            int idx = classFilter.LastIndexOfAny(new[] { ':', '.' });
            filterLeaf = idx >= 0 ? classFilter[(idx + 1)..] : classFilter;
        }

        var ct = CancellationToken.None;

        // ── Load config (same pattern as Program.cs) ────────────────────────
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

        var defaults = config.GetSection("Defaults");
        var iTwinId = defaults["ITwinId"]!;
        var iModelId = defaults["IModelId"]!;
        var changesetId = defaults["ChangesetId"]!;
        var iTwinGuid = Guid.Parse(iTwinId);

        var dbConfig = new DatabaseConfig();
        config.GetSection("Database").Bind(dbConfig);

        Console.WriteLine("");
        Console.WriteLine("   TRIAL  iModel geometry → centerline → staging  (all mapped classes)   ");
        Console.WriteLine("");
        Console.WriteLine($"  Environment : {env.ToUpper()}");
        Console.WriteLine($"  Service     : {serviceUrl}");
        Console.WriteLine($"  Classes     : {(filterLeaf is null ? "ALL mapped" : filterLeaf)}");
        Console.WriteLine($"  Limit / tol : {limit} element(s) per class / {tol.ToString(Inv)} m chord");
        Console.WriteLine($"  Mode        : {(dryRun ? "DRY-RUN (compute only, no insert)" : "STAGE (insert LINE/POLYGON rows)")}");
        Console.WriteLine();

        try
        {
            // ── Geometry service reachable? ─────────────────────────────────
            using var geomClient = new ITwinGeometryClient(serviceUrl);
            if (!await geomClient.IsHealthyAsync(ct))
            {
                Console.WriteLine($"[ERROR] Geometry service not reachable at {serviceUrl}.");
                Console.WriteLine("        Start it first:  cd imodel-data-import-agent ; npm run serve");
                return 1;
            }
            Console.WriteLine("[INFO] Geometry service is healthy.");

            // ── Authenticate (for coordinate conversion) ────────────────────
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

            // ── Build the staging targets: one per mapped class ─────────────
            // Each data_segment carries a "className" in its metadata + a feature type whose
            // submission is the staging bucket. Dedupe by class (first segment wins).
            var segments = await coreDb.GetAllDataSegmentsAsync(iTwinGuid);
            var targets = new List<(string ClassName, FeatureTypeSubmissionInfo Submission)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var seg in segments)
            {
                var cn = ExtractClassName(seg.Metadata);
                if (string.IsNullOrEmpty(cn)) continue;
                if (filterLeaf != null && !cn.Equals(filterLeaf, StringComparison.OrdinalIgnoreCase)) continue;
                if (!seen.Add(cn)) continue;

                var sub = await coreDb.GetFeatureTypeSubmissionAsync(iTwinGuid, seg.FeatureTypeId);
                if (sub is null)
                {
                    Console.WriteLine($"  [skip] {cn} — no feature_type_submission");
                    continue;
                }
                targets.Add((cn, sub));
            }

            if (targets.Count == 0)
            {
                Console.WriteLine("[WARN] No mapped classes with a submission to process.");
                return 1;
            }
            Console.WriteLine($"[INFO] {targets.Count} mapped class(es) to process.\n");

            // ── Per-class processing ────────────────────────────────────────
            var report = new List<(string ClassName, int Returned, int WithGeom, int SpineLines, int StoredLines, int Polys, int Failed)>();
            int grandSpine = 0, grandStored = 0, grandPolys = 0;
            bool gcsWarned = false;

            foreach (var (className, submission) in targets)
            {
                Console.WriteLine($"── {className}   (submission={submission.Id}  bucket={submission.BucketId})");

                GeometryResponse geom;
                try
                {
                    geom = await geomClient.GetGeometryByClassAsync(className, limit, tol, ct);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"   [error] geometry service: {ex.Message}");
                    report.Add((className, 0, 0, 0, 0, 0, 0));
                    continue;
                }

                int withGeom = 0, spineLines = 0, storedLines = 0, polys = 0, failed = 0;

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

                            // Spine if one can be formed; otherwise the hull polygon (still visible).
                            var (hullWkt, spineWkt, _) =
                                await coreDb.ComputeSpineFromPointCloudAsync(wgs, sfcFunc, pruneMinLength: 0);

                            if (!string.IsNullOrEmpty(spineWkt))
                            {
                                if (!dryRun)
                                {
                                    var fid = await coreDb.InsertStagingFeatureAsync(iTwinGuid, submission.Id, submission.BucketId);
                                    await coreDb.InsertStagingFeatureGeometryAsync(iTwinGuid, fid, submission.BucketId, "LINE", spineWkt!);
                                }
                                spineLines++;
                            }
                            else if (!string.IsNullOrEmpty(hullWkt))
                            {
                                if (!dryRun)
                                {
                                    var fid = await coreDb.InsertStagingFeatureAsync(iTwinGuid, submission.Id, submission.BucketId);
                                    await coreDb.InsertStagingFeatureGeometryAsync(iTwinGuid, fid, submission.BucketId, "POLYGON", hullWkt!);
                                }
                                polys++;
                            }
                            else failed++;
                        }
                        else
                        {
                            // ── No mesh → use STORED line graphics directly (e.g. alignments) ──
                            // The authored lineString/arc IS the centerline; no derivation needed.
                            var poly = ExtractLinePolyline(el);
                            if (poly.Count < 2) continue; // truly empty placeholder (no mesh, no lines)
                            withGeom++;

                            var converted = await coordConverter.ConvertBatchToWgs84Async(poly, ct);
                            var wgs = new List<(double Lon, double Lat)>(converted.Count);
                            foreach (var c in converted)
                                if (c.HasValue) wgs.Add((c.Value.Longitude, c.Value.Latitude));

                            var wkt = BuildLineStringWkt(wgs);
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

                            if (!dryRun)
                            {
                                var fid = await coreDb.InsertStagingFeatureAsync(iTwinGuid, submission.Id, submission.BucketId);
                                await coreDb.InsertStagingFeatureGeometryAsync(iTwinGuid, fid, submission.BucketId, "LINE", wkt);
                            }
                            storedLines++;
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Console.WriteLine($"   [warn] {el.ElementId}: {ex.Message.Split('\n')[0].Trim()}");
                    }
                }

                Console.WriteLine($"   returned={geom.Count}  withGeom={withGeom}  spineLINE={spineLines}  storedLINE={storedLines}  POLYGON={polys}  failed={failed}");
                report.Add((className, geom.Count, withGeom, spineLines, storedLines, polys, failed));
                grandSpine += spineLines; grandStored += storedLines; grandPolys += polys;
            }

            // ── Summary ─────────────────────────────────────────────────────
            Console.WriteLine();
            Console.WriteLine("──────────────────────────────── TRIAL SUMMARY ────────────────────────────────");
            Console.WriteLine("  (dLINE = centerline derived from mesh,  sLINE = stored line graphics e.g. alignments,  POLY = hull fallback)");
            Console.WriteLine($"  {"Class",-46} {"ret",5} {"geom",5} {"dLINE",5} {"sLINE",5} {"POLY",5} {"fail",5}");
            Console.WriteLine($"  {new string('-', 46)} {new string('-', 5)} {new string('-', 5)} {new string('-', 5)} {new string('-', 5)} {new string('-', 5)} {new string('-', 5)}");
            foreach (var r in report)
            {
                var name = r.ClassName.Length > 46 ? r.ClassName[..46] : r.ClassName;
                Console.WriteLine($"  {name,-46} {r.Returned,5} {r.WithGeom,5} {r.SpineLines,5} {r.StoredLines,5} {r.Polys,5} {r.Failed,5}");
            }
            Console.WriteLine($"  {new string('-', 46)} {new string('-', 5)} {new string('-', 5)} {new string('-', 5)} {new string('-', 5)} {new string('-', 5)} {new string('-', 5)}");
            Console.WriteLine($"  Staged: {grandSpine} dLINE + {grandStored} sLINE + {grandPolys} POLYGON = {grandSpine + grandStored + grandPolys}" +
                              $"{(dryRun ? "   (dry-run — nothing inserted)" : "")}");
            if (!dryRun && (grandSpine + grandStored + grandPolys) > 0)
                Console.WriteLine($"\n  Verify:  SELECT geometry_type, COUNT(*)\n" +
                                  $"           FROM import_staging_instance_geometries\n" +
                                  $"           WHERE itwin_id = '{iTwinId}'\n" +
                                  $"           GROUP BY geometry_type;");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n[FATAL] {ex.Message}");
            Console.WriteLine(ex.StackTrace);
            return 1;
        }
    }

    /// <summary>Read the "className" from a source_definition metadata JSON string (null if absent).</summary>
    private static string? ExtractClassName(string? metadataJson)
    {
        if (string.IsNullOrEmpty(metadataJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            return doc.RootElement.TryGetProperty("className", out var cn) ? cn.GetString() : null;
        }
        catch { return null; }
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

    /// <summary>Reconstruct the longest ordered 3D polyline from an element's STORED line graphics
    /// (flat XYZ vertices + index-pair segments). For alignment baselines this is the authored
    /// lineString/arc centerline, already in iModel world coordinates (metres).</summary>
    private static List<(double X, double Y, double Z)> ExtractLinePolyline(ElementGeometry el)
    {
        var best = new List<(double X, double Y, double Z)>();
        if (el.Lines?.Segments is null) return best;

        foreach (var set in el.Lines.Segments)
        {
            if (set.Points is null || set.Points.Count < 6) continue; // need ≥2 points (6 doubles)
            int nPts = set.Points.Count / 3;
            (double X, double Y, double Z) Pt(int i) =>
                (set.Points[i * 3], set.Points[i * 3 + 1], set.Points[i * 3 + 2]);

            // Segments come as index pairs; if absent, assume the points are already in path order.
            var edges = new List<(int A, int B)>();
            if (set.Indices != null && set.Indices.Count >= 2)
                for (int k = 0; k + 1 < set.Indices.Count; k += 2)
                    edges.Add((set.Indices[k], set.Indices[k + 1]));
            else
                for (int i = 0; i + 1 < nPts; i++)
                    edges.Add((i, i + 1));

            var ordered = ChainEdges(edges, nPts);
            var poly = ordered.Where(i => i >= 0 && i < nPts).Select(Pt).ToList();
            if (poly.Count > best.Count) best = poly;
        }
        return best;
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

        // Prefer a path endpoint (degree 1); fall back to the lowest index (closed loop).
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
                if (usedEdges.Add(key)) { next = nb; break; } // Add returns true if newly seen
            }
            if (next < 0) break;
            order.Add(next);
            current = next;
        }
        return order;
    }

    /// <summary>Build a LINESTRING WKT (EPSG:4326) from ordered WGS84 vertices, dropping
    /// consecutive duplicates. Returns null if fewer than 2 distinct points remain.</summary>
    private static string? BuildLineStringWkt(IReadOnlyList<(double Lon, double Lat)> pts)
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
        return coords.Count >= 2 ? $"LINESTRING ({string.Join(", ", coords)})" : null;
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
                d[key] = "true"; // boolean flag
            }
        }
        return d;
    }
}
