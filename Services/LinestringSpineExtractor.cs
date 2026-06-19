using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Linemerge;
using NetTopologySuite.Simplify;
using System.Text;
using System.Text.Json;

namespace iModelImportConsole.Services;

/// <summary>
/// Extracts a single centerline spine from a road/track MULTILINESTRING
/// that lies inside a corridor polygon.
///
/// Algorithm:
///   1. Parse the MULTILINESTRING and optionally clip it to the polygon.
///   2. Use NTS LineMerger to join touching segments into connected paths.
///   3. Build an undirected adjacency graph from the merged-path vertices.
///   4. Find the two degree-1 (leaf) nodes that are geographically farthest apart
///      — these are the two end-caps of the corridor.
///   5. BFS from leaf-A to leaf-B → single connected LINESTRING spine.
///   6. Write a GeoJSON FeatureCollection (EPSG:3857) containing:
///        • the polygon boundary
///        • the original multilinestring network
///        • the extracted centerline spine
/// </summary>
public static class LinestringSpineExtractor
{
    // EPSG:3857 – Web Mercator (coordinates in metres)
    private static readonly GeometryFactory Gf =
        new(new PrecisionModel(1_000.0), 3857);   // 1 mm snap precision

    // Round to 1 decimal place → 10 cm node key for EPSG:3857 (metres)
    private const int KeyPrecision = 1;
    private static string CKey(Coordinate c) =>
        $"{Math.Round(c.X, KeyPrecision)},{Math.Round(c.Y, KeyPrecision)}";

    // ─────────────────────────────────────────────────────────────────────────
    //  Public entry point
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads the multilinestring and polygon WKT files, extracts the spine,
    /// and writes a GeoJSON file at <paramref name="outputPath"/>.
    /// </summary>
    /// <returns>Summary statistics string.</returns>
    public static (string Summary, string SpineWkt) ExtractSpineToGeoJson(
        string multistringWktPath,
        string polygonWktPath,
        string outputPath)
    {
        Console.WriteLine("\n──────────────────────────────────────────────────────────");
        Console.WriteLine("  LINESTRING SPINE EXTRACTION");
        Console.WriteLine("──────────────────────────────────────────────────────────");

        // ── Read files ────────────────────────────────────────────────────────
        var mlWkt = File.ReadAllText(multistringWktPath).Trim();
        var polyWkt = File.ReadAllText(polygonWktPath).Trim();

        Console.WriteLine($"  Multilinestring file : {Path.GetFileName(multistringWktPath)}");
        Console.WriteLine($"  Polygon file         : {Path.GetFileName(polygonWktPath)}");

#pragma warning disable CS0618
        var reader = new WKTReader(Gf);
#pragma warning restore CS0618

        // ── Parse geometries ──────────────────────────────────────────────────
        var mlGeom = reader.Read(mlWkt)
            ?? throw new InvalidOperationException("Could not parse multilinestring WKT.");

        MultiLineString ml = mlGeom switch
        {
            MultiLineString m => m,
            LineString ls => Gf.CreateMultiLineString(new[] { ls }),
            _ => throw new InvalidOperationException(
                                     $"Expected MULTILINESTRING, got {mlGeom.GeometryType}.")
        };

        var polyGeom = reader.Read(polyWkt)
            ?? throw new InvalidOperationException("Could not parse polygon WKT.");

        Polygon polygon = polyGeom switch
        {
            Polygon p => p,
            MultiPolygon mp => (Polygon)mp.GetGeometryN(0),
            _ => throw new InvalidOperationException(
                                   $"Expected POLYGON, got {polyGeom.GeometryType}.")
        };

        Console.WriteLine($"  Raw segment count    : {ml.NumGeometries}");

        // ── 1. LineMerger – join touching segments into connected paths ────────
        var merger = new LineMerger();
        merger.Add((Geometry)ml);
        var mergedLines = merger.GetMergedLineStrings()
                                .Cast<LineString>()
                                .ToList();

        Console.WriteLine($"  After LineMerge      : {mergedLines.Count} connected path(s)");

        // ── 2. Build coordinate-level adjacency graph ─────────────────────────
        //  Every vertex in every merged line is a node.
        //  Consecutive vertices in a merged line form a graph edge.
        var adj = new Dictionary<string, HashSet<string>>();
        var coordById = new Dictionary<string, Coordinate>();

        void EnsureNode(Coordinate c)
        {
            var k = CKey(c);
            coordById.TryAdd(k, c);
            adj.TryAdd(k, new HashSet<string>());
        }

        foreach (var line in mergedLines)
        {
            var coords = line.Coordinates;
            for (int i = 0; i < coords.Length; i++)
            {
                EnsureNode(coords[i]);
                if (i > 0)
                {
                    var k0 = CKey(coords[i - 1]);
                    var k1 = CKey(coords[i]);
                    if (k0 != k1)
                    {
                        adj[k0].Add(k1);
                        adj[k1].Add(k0);
                    }
                }
            }
        }

        Console.WriteLine($"  Graph nodes          : {adj.Count}");
        int edgeCount = adj.Values.Sum(n => n.Count) / 2;
        Console.WriteLine($"  Graph edges          : {edgeCount}");

        // ── 3. Find leaf nodes (degree 1) ─────────────────────────────────────
        var leaves = adj.Where(kv => kv.Value.Count == 1)
                        .Select(kv => kv.Key)
                        .ToList();

        Console.WriteLine($"  Leaf nodes           : {leaves.Count}");

        // Fallback for closed networks (no degree-1 nodes): use all nodes
        if (leaves.Count < 2)
            leaves = adj.Keys.ToList();

        // ── 4. Find the two farthest-apart leaves (corridor end-caps) ─────────
        string endA = leaves[0], endB = leaves[0];
        double bestDist = 0;

        // O(L²) scan – acceptable for typical network sizes
        for (int i = 0; i < leaves.Count; i++)
            for (int j = i + 1; j < leaves.Count; j++)
            {
                double d = coordById[leaves[i]].Distance(coordById[leaves[j]]);
                if (d > bestDist)
                {
                    bestDist = d;
                    endA = leaves[i];
                    endB = leaves[j];
                }
            }

        Console.WriteLine($"  Spine endpoint dist  : {bestDist:F0} m");

        // ── 5. BFS from endA → endB ───────────────────────────────────────────
        var prev = new Dictionary<string, string?> { [endA] = null };
        var queue = new Queue<string>();
        queue.Enqueue(endA);
        bool found = false;

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur == endB) { found = true; break; }
            foreach (var nb in adj[cur])
            {
                if (!prev.ContainsKey(nb))
                {
                    prev[nb] = cur;
                    queue.Enqueue(nb);
                }
            }
        }

        if (!found)
        {
            Console.WriteLine(
                "[WARN] BFS could not find a connected path between the two farthest " +
                "leaves. Falling back to the longest individual merged line.");

            var longestLine = mergedLines.OrderByDescending(l => l.Length).First();
            WriteGeoJson(outputPath, polygon, ml, longestLine, isFallback: true);

            double fallbackLenKm = longestLine.Length / 1000.0;
            var fallbackWkt = new WKTWriter().Write(longestLine);
            return ($"FALLBACK spine: {longestLine.NumPoints} vertices, {fallbackLenKm:F2} km", fallbackWkt);
        }

        // ── 6. Reconstruct spine path ─────────────────────────────────────────
        var pathCoords = new List<Coordinate>();
        for (string? k = endB; k != null;)
        {
            pathCoords.Add(coordById[k]);
            prev.TryGetValue(k, out k);
        }
        pathCoords.Reverse();   // endA → endB

        if (pathCoords.Count < 2)
            throw new InvalidOperationException(
                "Path reconstruction produced fewer than 2 points.");

        var spine = Gf.CreateLineString(pathCoords.ToArray());
        double spineLenKm = spine.Length / 1000.0;

        Console.WriteLine($"  Spine vertices       : {spine.NumPoints}");
        Console.WriteLine($"  Spine length         : {spineLenKm:F2} km");

        // ── 7. Write GeoJSON ──────────────────────────────────────────────────
        WriteGeoJson(outputPath, polygon, ml, spine, isFallback: false);

        Console.WriteLine($"\n  ✓ GeoJSON written → {outputPath}");
        Console.WriteLine("    Open in QGIS: Layer > Add Layer > Add Vector Layer");
        Console.WriteLine("──────────────────────────────────────────────────────────\n");

        var spineWkt = new WKTWriter().Write(spine);
        return ($"Spine: {spine.NumPoints} vertices, {spineLenKm:F2} km", spineWkt);
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  GeoJSON writer
    // ─────────────────────────────────────────────────────────────────────────

    private static void WriteGeoJson(
        string outputPath,
        Polygon polygon,
        MultiLineString network,
        LineString spine,
        bool isFallback)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"type\": \"FeatureCollection\",");

        // EPSG:3857 CRS – recognised by QGIS and most GIS tools
        sb.AppendLine("  \"crs\": {");
        sb.AppendLine("    \"type\": \"name\",");
        sb.AppendLine("    \"properties\": {");
        sb.AppendLine("      \"name\": \"urn:ogc:def:crs:EPSG::3857\"");
        sb.AppendLine("    }");
        sb.AppendLine("  },");
        sb.AppendLine("  \"features\": [");

        // Feature 1 – Polygon boundary
        sb.AppendLine("    {");
        sb.AppendLine("      \"type\": \"Feature\",");
        sb.AppendLine("      \"properties\": { \"name\": \"Polygon Boundary\", \"layer\": \"boundary\" },");
        sb.Append("      \"geometry\": ");
        sb.AppendLine(GeomToGeoJsonGeometry(polygon));
        sb.AppendLine("    },");

        // Feature 2 – Original network (MultiLineString)
        sb.AppendLine("    {");
        sb.AppendLine("      \"type\": \"Feature\",");
        sb.AppendLine("      \"properties\": { \"name\": \"Network Segments\", \"layer\": \"network\", \"count\": " + network.NumGeometries + " },");
        sb.Append("      \"geometry\": ");
        sb.AppendLine(GeomToGeoJsonGeometry(network));
        sb.AppendLine("    },");

        // Feature 3 – Extracted spine
        sb.AppendLine("    {");
        sb.AppendLine("      \"type\": \"Feature\",");
        sb.Append("      \"properties\": { \"name\": \"Centerline Spine\", \"layer\": \"centerline\", ");
        sb.Append($"\"vertices\": {spine.NumPoints}, ");
        sb.Append($"\"length_m\": {spine.Length:F1}, ");
        sb.Append($"\"is_fallback\": {isFallback.ToString().ToLower()} ");
        sb.AppendLine("},");
        sb.Append("      \"geometry\": ");
        sb.AppendLine(GeomToGeoJsonGeometry(spine));
        sb.AppendLine("    }");

        sb.AppendLine("  ]");
        sb.Append("}");

        File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Geometry → GeoJSON geometry object (inline, no NTS GeoJsonWriter dep)
    // ─────────────────────────────────────────────────────────────────────────

    private static string GeomToGeoJsonGeometry(Geometry geom)
    {
        return geom switch
        {
            Point pt => PointJson(pt.Coordinate),
            LineString ls => $"{{ \"type\": \"LineString\", \"coordinates\": [{CoordSeqJson(ls.Coordinates)}] }}",
            MultiLineString m => MultiLineStringJson(m),
            Polygon p => PolygonJson(p),
            MultiPolygon mp => MultiPolygonJson(mp),
            _ => "null"
        };
    }

    private static string PointJson(Coordinate c) =>
        $"{{ \"type\": \"Point\", \"coordinates\": [{c.X:F4}, {c.Y:F4}] }}";

    private static string CoordSeqJson(Coordinate[] coords)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < coords.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append($"[{coords[i].X:F4}, {coords[i].Y:F4}]");
        }
        return sb.ToString();
    }

    private static string RingJson(Coordinate[] ring)
    {
        var closed = ring[^1].Equals2D(ring[0])
            ? ring
            : ring.Concat(new[] { ring[0] }).ToArray();
        return $"[{CoordSeqJson(closed)}]";
    }

    private static string PolygonJson(Polygon p)
    {
        var sb = new StringBuilder("{ \"type\": \"Polygon\", \"coordinates\": [");
        sb.Append(RingJson(p.ExteriorRing.Coordinates));
        for (int i = 0; i < p.NumInteriorRings; i++)
            sb.Append(", ").Append(RingJson(p.GetInteriorRingN(i).Coordinates));
        sb.Append("] }");
        return sb.ToString();
    }

    private static string MultiPolygonJson(MultiPolygon mp)
    {
        var parts = Enumerable.Range(0, mp.NumGeometries)
                              .Select(i => PolygonJson((Polygon)mp.GetGeometryN(i)));
        return $"{{ \"type\": \"MultiPolygon\", \"coordinates\": [{string.Join(", ", parts.Select(p => p.Replace("{ \"type\": \"Polygon\", \"coordinates\": ", "").TrimEnd('}')))}] }}";
    }

    private static string MultiLineStringJson(MultiLineString ml)
    {
        var sb = new StringBuilder("{ \"type\": \"MultiLineString\", \"coordinates\": [");
        for (int i = 0; i < ml.NumGeometries; i++)
        {
            if (i > 0) sb.Append(", ");
            var ls = (LineString)ml.GetGeometryN(i);
            sb.Append($"[{CoordSeqJson(ls.Coordinates)}]");
        }
        sb.Append("] }");
        return sb.ToString();
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  WKT-in / WKT-out spine — accepts any CRS, no file I/O
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Extracts the longest-path spine from a MULTILINESTRING WKT string.
    /// Same LineMerger → adjacency graph → BFS algorithm as
    /// <see cref="ExtractSpineToGeoJson"/> but accepts WKT directly so it can
    /// be chained after
    /// <see cref="PolygonCenterlineExtractor.ExtractInteriorSkeletonWkt"/>.
    /// </summary>
    /// <param name="multilineWkt">WKT MULTILINESTRING in any CRS.</param>
    /// <param name="srid">SRID. 3857 = metres, 4326 = degrees.</param>
    /// <param name="keyPrecision">
    ///   Decimal places for node key rounding.
    ///   EPSG:3857: 1 (10 cm).  EPSG:4326: 8 (≈1 mm).
    /// </param>
    public static (string Summary, string SpineWkt) ExtractSpineFromMultilineWkt(
        string multilineWkt, int srid = 3857, int keyPrecision = 1,
        double pruneMinLength = 0.0, double simplifyTolerance = 0.0,
        bool pruneTines = false)
    {
        var gf = srid == 3857
            ? new GeometryFactory(new PrecisionModel(1_000.0), srid)
            : new GeometryFactory(new PrecisionModel(PrecisionModels.Floating), srid);

        string NKey(Coordinate c) =>
            $"{Math.Round(c.X, keyPrecision)},{Math.Round(c.Y, keyPrecision)}";

#pragma warning disable CS0618
        var reader = new WKTReader(gf);
#pragma warning restore CS0618

        var mlGeom = reader.Read(multilineWkt.Trim())
                     ?? throw new InvalidOperationException("Could not parse MULTILINESTRING WKT.");

        MultiLineString ml = mlGeom switch
        {
            MultiLineString m => m,
            LineString ls => gf.CreateMultiLineString(new[] { ls }),
            _ => throw new InvalidOperationException(
                                     $"Expected MULTILINESTRING, got {mlGeom.GeometryType}.")
        };

        Console.WriteLine($"  Raw skeleton segments  : {ml.NumGeometries}");
        Console.WriteLine($"  Medial axis WKT        : {new WKTWriter { OutputOrdinates = Ordinates.XY }.Write(ml)}");

        // LineMerger
        var merger = new LineMerger();
        merger.Add((Geometry)ml);
        var mergedLines = merger.GetMergedLineStrings().Cast<LineString>().ToList();
        Console.WriteLine($"  After LineMerge        : {mergedLines.Count} connected path(s)");

        // Fallback: LineMerge returns 0 for a complete closed ring where every node
        // has degree 2 (no free endpoints to start from). Use the original segments.
        if (mergedLines.Count == 0 && ml.NumGeometries > 0)
        {
            Console.WriteLine("  [WARN] LineMerge returned 0 paths — using raw segments as fallback.");
            mergedLines = Enumerable.Range(0, ml.NumGeometries)
                                    .Select(i => ml.GetGeometryN(i))
                                    .OfType<LineString>()
                                    .Where(ls => ls.NumPoints >= 2 && ls.Length > 0)
                                    .ToList();
        }

        // Adjacency graph
        var adj = new Dictionary<string, HashSet<string>>();
        var coordById = new Dictionary<string, Coordinate>();

        void EnsureNode(Coordinate c)
        {
            var k = NKey(c);
            coordById.TryAdd(k, c);
            adj.TryAdd(k, new HashSet<string>());
        }

        foreach (var line in mergedLines)
        {
            var coords = line.Coordinates;
            for (int i = 0; i < coords.Length; i++)
            {
                EnsureNode(coords[i]);
                if (i > 0)
                {
                    var k0 = NKey(coords[i - 1]);
                    var k1 = NKey(coords[i]);
                    if (k0 != k1) { adj[k0].Add(k1); adj[k1].Add(k0); }
                }
            }
        }

        Console.WriteLine($"  Graph nodes            : {adj.Count}");
        Console.WriteLine($"  Graph edges            : {adj.Values.Sum(n => n.Count) / 2}");

        // Guard: if graph is still empty here, every segment was zero-length or degenerate.
        if (adj.Count == 0)
        {
            Console.WriteLine("  [WARN] Empty adjacency graph — all segments degenerate. Cannot extract spine.");
            return ("Spine: failed (degenerate geometry)", string.Empty);
        }

        // ── Prune short dead-end branches ─────────────────────────────────────
        // Removes noisy spurs from the Voronoi skeleton so BFS finds the clean
        // main trunk instead of meandering through every side branch.
        if (pruneMinLength > 0)
        {
            string unitStr = srid == 3857 ? $"{pruneMinLength:F0} m" : $"{pruneMinLength}\u00b0";
            Console.WriteLine($"  Pruning branches < {unitStr}...");
            PruneShortBranches(adj, coordById, pruneMinLength);

            // Guard: if pruning removed everything useful, skip pruning result
            // and BFS will fall back to the longest raw merged segment below.
            int remainingEdges = adj.Values.Sum(n => n.Count) / 2;
            if (adj.Count < 2 || remainingEdges == 0)
            {
                Console.WriteLine($"  [WARN] Pruning removed all edges (graph too small) \u2014 using raw segments.");
                // Rebuild graph from mergedLines without pruning
                adj.Clear(); coordById.Clear();
                foreach (var line in mergedLines)
                {
                    var coords = line.Coordinates;
                    for (int i = 0; i < coords.Length; i++)
                    {
                        EnsureNode(coords[i]);
                        if (i > 0)
                        {
                            var k0 = NKey(coords[i - 1]);
                            var k1 = NKey(coords[i]);
                            if (k0 != k1) { adj[k0].Add(k1); adj[k1].Add(k0); }
                        }
                    }
                }
            }
        }

        // ── Trim end "corner tines" so the centerline ends straight (no diagonal hook) ──
        // The medial axis of a blunt-ended footprint (e.g. a bridge Deck) forks toward the two
        // end corners; the longest leaf-to-leaf path would otherwise hook diagonally into a
        // corner and render as a curved end. Trim those short tines — capped at half the
        // farthest-leaf span so genuine long branches survive — leaving a clean central trunk.
        if (pruneTines)
        {
            var preLeaves = adj.Where(kv => kv.Value.Count == 1).Select(kv => kv.Key).ToList();
            if (preLeaves.Count < 2) preLeaves = adj.Keys.ToList();
            double farthest = 0;
            for (int i = 0; i < preLeaves.Count; i++)
                for (int j = i + 1; j < preLeaves.Count; j++)
                {
                    double d = coordById[preLeaves[i]].Distance(coordById[preLeaves[j]]);
                    if (d > farthest) farthest = d;
                }
            if (farthest > 0)
            {
                Console.WriteLine($"  Trimming end tines (cap {0.5 * farthest:G6})...");
                PruneTinesToTrunk(adj, coordById, 0.5 * farthest);
            }
        }

        // Leaf nodes
        var leaves = adj.Where(kv => kv.Value.Count == 1).Select(kv => kv.Key).ToList();
        Console.WriteLine($"  Leaf nodes             : {leaves.Count}");
        if (leaves.Count < 2) leaves = adj.Keys.ToList();

        // Farthest pair
        string endA = leaves[0], endB = leaves[0];
        double bestDist = 0;
        for (int i = 0; i < leaves.Count; i++)
            for (int j = i + 1; j < leaves.Count; j++)
            {
                double d = coordById[leaves[i]].Distance(coordById[leaves[j]]);
                if (d > bestDist) { bestDist = d; endA = leaves[i]; endB = leaves[j]; }
            }

        double distKm = srid == 3857 ? bestDist / 1000.0 : bestDist * 111.0;
        string distStr = srid == 3857 ? $"{bestDist:F0} m" : $"{bestDist:F6}°";
        Console.WriteLine($"  Endpoint distance      : {distStr}  ({distKm:F1} km approx)");

        // BFS
        var prev = new Dictionary<string, string?> { [endA] = null };
        var queue = new Queue<string>();
        queue.Enqueue(endA);
        bool found = false;

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur == endB) { found = true; break; }
            foreach (var nb in adj[cur])
                if (!prev.ContainsKey(nb)) { prev[nb] = cur; queue.Enqueue(nb); }
        }

        LineString spine;
        if (!found)
        {
            Console.WriteLine("  [WARN] BFS path not found — falling back to longest merged segment.");
            spine = mergedLines.OrderByDescending(l => l.Length).First();
        }
        else
        {
            var pathCoords = new List<Coordinate>();
            for (string? k = endB; k != null;)
            {
                pathCoords.Add(coordById[k]);
                prev.TryGetValue(k, out k);
            }
            pathCoords.Reverse();
            spine = gf.CreateLineString(pathCoords.ToArray());
        }

        // ── Straighten end hooks (deck blunt-end medial-axis artifact) ────────
        // The medial axis of a blunt-ended footprint bends toward an end corner, so the BFS
        // longest path can finish with a short, sharply-angled "hook" even though LineMerger
        // fused it into one degree-2 path (no graph branch for PruneTines to catch). Trim end
        // vertices whose segment turns sharply versus the next interior segment — this removes
        // the corner hook while preserving gradual, genuine centerline curvature.
        if (pruneTines && spine.NumPoints > 3)
        {
            var deburred = DeburrSpineEnds(spine.Coordinates, cornerDeg: 18.0, isDegrees: srid != 3857);
            if (deburred.Length >= 2 &&
                (deburred.Length != spine.NumPoints ||
                 !deburred[0].Equals2D(spine.Coordinates[0]) ||
                 !deburred[^1].Equals2D(spine.Coordinates[^1])))
            {
                Console.WriteLine($"  After end-straighten   : {deburred.Length} vertices (was {spine.NumPoints})");
                spine = gf.CreateLineString(deburred);
            }
        }

        // ── Douglas-Peucker simplification ────────────────────────────────────
        if (simplifyTolerance > 0)
        {
            var simplified = DouglasPeuckerSimplifier.Simplify(spine, simplifyTolerance);
            if (simplified is LineString sl && sl.NumPoints >= 2)
            {
                Console.WriteLine($"  After simplify         : {sl.NumPoints} vertices (was {spine.NumPoints})");
                spine = sl;
            }
        }

        double spineLenKm;
        if (srid == 3857)
        {
            // EPSG:3857 (Web Mercator) – coordinates in meters
            spineLenKm = spine.Length / 1000.0;
        }
        else if (srid == 4326)
        {
            // EPSG:4326 (WGS84) – coordinates in degrees
            // Calculate geodetic distance using Haversine formula (more accurate than * 111)
            spineLenKm = CalculateGeodesticLength(spine);
        }
        else
        {
            // Unknown SRID – assume meters
            spineLenKm = spine.Length / 1000.0;
        }

        Console.WriteLine($"  Spine vertices         : {spine.NumPoints}");
        Console.WriteLine($"  Spine WKT              : {new WKTWriter { OutputOrdinates = Ordinates.XY }.Write(spine)}");
        Console.WriteLine($"  Spine length           : {spineLenKm:F2} km");

        return ($"Spine: {spine.NumPoints} vertices, {spineLenKm:F2} km",
                new WKTWriter { OutputOrdinates = Ordinates.XY }.Write(spine));
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Skeleton branch pruning
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Iteratively removes short dead-end branches from the adjacency graph.
    /// A branch is the chain of nodes from a leaf (degree=1) back to the
    /// nearest junction (degree≠2). If the chain's total length is less than
    /// <paramref name="minLength"/>, every node in the chain (except the junction)
    /// is removed. Repeats until no more short branches exist.
    /// This leaves only the long main trunk, which BFS then traverses cleanly.
    /// </summary>
    private static void PruneShortBranches(
        Dictionary<string, HashSet<string>> adj,
        Dictionary<string, Coordinate> coordById,
        double minLength)
    {
        bool changed = true;
        int totalRemoved = 0;

        while (changed)
        {
            changed = false;
            var leaves = adj.Where(kv => kv.Value.Count == 1)
                            .Select(kv => kv.Key)
                            .ToList();

            foreach (var leaf in leaves)
            {
                if (!adj.ContainsKey(leaf) || adj[leaf].Count != 1) continue;

                // Trace branch nodes from leaf toward nearest junction
                var branch = new List<string>();
                double branchLen = 0;
                var cur = leaf;
                string? prev = null;

                while (adj.ContainsKey(cur))
                {
                    branch.Add(cur);
                    var neighbors = adj[cur].Where(n => n != prev).ToList();
                    if (neighbors.Count == 0) break;
                    var next = neighbors[0];
                    if (!adj.ContainsKey(next)) break;
                    branchLen += coordById[cur].Distance(coordById[next]);
                    if (adj[next].Count != 2)
                        break;          // reached junction or another leaf — stop, keep 'next'
                    prev = cur;
                    cur = next;
                }

                if (branchLen >= minLength) continue;

                // Remove all traced nodes; disconnect each from its neighbours
                foreach (var node in branch)
                {
                    if (!adj.ContainsKey(node)) continue;
                    foreach (var nb in adj[node].ToList())
                        if (adj.ContainsKey(nb)) adj[nb].Remove(node);
                    adj.Remove(node);
                    coordById.Remove(node);
                }
                totalRemoved += branch.Count;
                changed = true;
            }
        }

        Console.WriteLine($"  After pruning          : {adj.Count} nodes, " +
                          $"{adj.Values.Sum(n => n.Count) / 2} edges " +
                          $"(removed {totalRemoved} stub nodes)");
    }

    /// <summary>
    /// Trims the short "corner tines" the medial axis grows at each blunt end of a roughly
    /// rectangular footprint (e.g. a bridge Deck), which otherwise make the BFS longest-path hook
    /// diagonally into a corner and produce a curved end instead of a straight centerline.
    ///
    /// Iteratively removes the SHORTEST leaf→junction branch while more than two leaves remain,
    /// but never removes a branch longer than <paramref name="maxTineLength"/> (so genuine long
    /// branches in a real network are preserved). For a caterpillar-shaped deck skeleton this
    /// reduces the graph to its two end-junctions joined by the clean central trunk.
    /// </summary>
    private static void PruneTinesToTrunk(
        Dictionary<string, HashSet<string>> adj,
        Dictionary<string, Coordinate> coordById,
        double maxTineLength)
    {
        // Trace a leaf's branch (chain of degree-2 nodes) to the nearest junction,
        // returning the ordered chain nodes (excluding the junction) and its length.
        (List<string> nodes, double len) TraceBranch(string leaf)
        {
            var nodes = new List<string>();
            double len = 0;
            var cur = leaf;
            string? prev = null;
            while (adj.ContainsKey(cur))
            {
                nodes.Add(cur);
                var neighbors = adj[cur].Where(n => n != prev).ToList();
                if (neighbors.Count == 0) break;
                var next = neighbors[0];
                if (!adj.ContainsKey(next)) break;
                len += coordById[cur].Distance(coordById[next]);
                if (adj[next].Count != 2) break; // reached junction or another leaf — stop
                prev = cur; cur = next;
            }
            return (nodes, len);
        }

        int removed = 0;
        while (true)
        {
            var leaves = adj.Where(kv => kv.Value.Count == 1).Select(kv => kv.Key).ToList();
            if (leaves.Count <= 2) break;

            // Find the shortest leaf branch.
            List<string>? shortNodes = null;
            double shortLen = double.MaxValue;
            foreach (var leaf in leaves)
            {
                if (!adj.ContainsKey(leaf) || adj[leaf].Count != 1) continue;
                var (nodes, len) = TraceBranch(leaf);
                if (len < shortLen) { shortLen = len; shortNodes = nodes; }
            }

            if (shortNodes is null) break;
            if (shortLen >= maxTineLength) break; // remaining branches are all "real" — stop

            // Remove the shortest branch's chain nodes, keeping the junction.
            foreach (var node in shortNodes)
            {
                if (!adj.ContainsKey(node)) continue;
                foreach (var nb in adj[node].ToList())
                    if (adj.ContainsKey(nb)) adj[nb].Remove(node);
                adj.Remove(node);
                coordById.Remove(node);
            }
            removed += shortNodes.Count;
        }

        Console.WriteLine($"  After tine-trim        : {adj.Count} nodes, " +
                          $"{adj.Values.Sum(n => n.Count) / 2} edges (removed {removed} tine nodes)");
    }

    /// <summary>
    /// Straightens each END of a finished spine so a bridge Deck (or any blunt-ended footprint)
    /// gets a clean centerline instead of a diagonal "hook". The medial axis forks toward the two
    /// end corners, so after LineMerge the BFS longest-path usually ends with a short, roughly
    /// STRAIGHT tail that meets the trunk at a sharp corner. Because the tail's own internal turns
    /// are near zero, a simple neighbour-angle test misses it — the sharp corner is at the tail's
    /// INNER end, not at the very tip.
    ///
    /// For each end we therefore find the FIRST sharp corner (turn &gt; <paramref name="cornerDeg"/>)
    /// lying within the outer third of the polyline; everything outside that corner is the fork
    /// tail. The tail is replaced by a single point — the original end-tip PROJECTED onto the trunk
    /// line — so the centerline stays full-length but its end is collinear with the trunk (no hook).
    /// Gentle genuine curvature (per-vertex turns of a few degrees) and corners in the middle of the
    /// deck are left untouched.
    /// </summary>
    /// <param name="pts">Ordered spine coordinates.</param>
    /// <param name="cornerDeg">Turn angle (deg) marking the tail→trunk corner. ≈18° cleanly
    ///   separates artifact corners (typically 25–45°) from real curvature (&lt;5°/vertex).</param>
    /// <param name="isDegrees">True for EPSG:4326: longitude is scaled by cos(lat) so geometry is
    ///   measured in true (metric) space rather than distorted degree space.</param>
    private static Coordinate[] DeburrSpineEnds(Coordinate[] pts, double cornerDeg, bool isDegrees)
    {
        if (pts.Length <= 3) return pts;

        double scale = 1.0;
        if (isDegrees)
        {
            double meanLatDeg = pts.Average(p => p.Y);
            scale = Math.Max(0.01, Math.Cos(meanLatDeg * Math.PI / 180.0));
        }

        // Clean the front end, mirror to clean the back end, mirror back.
        var work = TrimForkTail(pts.ToList(), cornerDeg, scale);
        work.Reverse();
        work = TrimForkTail(work, cornerDeg, scale);
        work.Reverse();
        return work.ToArray();
    }

    /// <summary>
    /// Removes the fork "tail" at the FRONT (index 0) of a spine, replacing it with the front-tip
    /// projected onto the trunk line so the end becomes collinear with the trunk. Returns the input
    /// unchanged when no near-end corner is found. <paramref name="scale"/> multiplies X (longitude)
    /// so distance/angle maths are isotropic; the synthesized point is converted back by dividing X.
    /// </summary>
    private static List<Coordinate> TrimForkTail(List<Coordinate> p, double cornerDeg, double scale)
    {
        int n = p.Count;
        if (n <= 3) return p;

        double X(int i) => p[i].X * scale;
        double Y(int i) => p[i].Y;
        (double x, double y)? Unit(int a, int b)
        {
            double dx = X(b) - X(a), dy = Y(b) - Y(a);
            double len = Math.Sqrt(dx * dx + dy * dy);
            return len < 1e-12 ? null : (dx / len, dy / len);
        }
        double Seg(int a, int b)
        {
            double dx = X(b) - X(a), dy = Y(b) - Y(a);
            return Math.Sqrt(dx * dx + dy * dy);
        }
        double TurnDeg(int i)
        {
            var d1 = Unit(i - 1, i); var d2 = Unit(i, i + 1);
            if (d1 is null || d2 is null) return 0.0;
            double dot = Math.Max(-1.0, Math.Min(1.0, d1.Value.x * d2.Value.x + d1.Value.y * d2.Value.y));
            return Math.Acos(dot) * 180.0 / Math.PI;
        }

        double total = 0; for (int i = 1; i < n; i++) total += Seg(i - 1, i);
        if (total <= 0) return p;
        // Outer-zone cap: the fork tail is always the SHORTER side of its corner, so allow it to
        // reach up to ~45% of the length (covers stubby decks where one tail is a single long
        // segment) while still refusing to "straighten" a genuine bend at/after the mid-point.
        double endZone = 0.45 * total;

        // First sharp corner within the front end-zone marks the inner end of the fork tail.
        int c = -1; double cum = 0;
        for (int i = 1; i < n - 1; i++)
        {
            cum += Seg(i - 1, i);
            if (cum > endZone) break;
            if (TurnDeg(i) > cornerDeg) { c = i; break; }
        }
        if (c < 1) return p;                 // no near-end corner → nothing to straighten

        var d = Unit(c, c + 1);
        if (d is null) return p;

        // Project the original front tip (index 0) onto the trunk line through p[c] along d.
        double px = X(0) - X(c), py = Y(0) - Y(c);
        double t = px * d.Value.x + py * d.Value.y;

        var result = new List<Coordinate>(n);
        if (t < 0)
        {
            // Tip lies "behind" the trunk → replace tail with a collinear straight stub of equal reach.
            double nx = X(c) + t * d.Value.x;
            double ny = Y(c) + t * d.Value.y;
            result.Add(new Coordinate(nx / scale, ny));
        }
        // else (degenerate: tip ahead of trunk) → simply drop the tail with no stub.
        for (int i = c; i < n; i++) result.Add(p[i]);
        return result.Count >= 2 ? result : p;
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Polygon boundary → MULTILINESTRING converter (EPSG:3857)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Converts a polygon's exterior ring into a MULTILINESTRING where every
    /// consecutive pair of ring vertices becomes one separate line segment —
    /// exactly the same format as a road-network MULTILINESTRING file.
    ///
    /// The resulting MULTILINESTRING can be fed directly into
    /// <see cref="ExtractSpineFromMultilineWkt"/> to extract a spine.
    ///
    /// Example output for a 4-vertex ring:
    ///   MULTILINESTRING ((x0 y0, x1 y1),(x1 y1, x2 y2),(x2 y2, x3 y3),(x3 y3, x0 y0))
    /// </summary>
    /// <param name="polygonWkt">WKT POLYGON in EPSG:3857 (metres).</param>
    /// <param name="outputPath">
    ///   Optional. If provided, the MULTILINESTRING WKT is saved to this file.
    /// </param>
    /// <returns>WKT MULTILINESTRING in EPSG:3857.</returns>
    /// <summary>
    /// Converts a polygon's exterior ring into a MULTILINESTRING where each
    /// consecutive vertex pair becomes one segment — identical format to the
    /// road network MULTILINESTRING used by the BFS spine extractor.
    /// Works with any CRS (EPSG:3857, EPSG:4326, etc.) — coordinates are
    /// preserved as-is; only the topology is changed.
    /// </summary>
    /// <param name="polygonWkt">WKT POLYGON in any CRS.</param>
    /// <param name="outputPath">Optional file path to save the result.</param>
    public static string ConvertPolygonBoundaryToMultilineWkt(
        string polygonWkt, string? outputPath = null)
    {
        // Use floating-precision reader so coordinates are NOT snapped.
        // The static Gf uses PrecisionModel(1000) — fine for EPSG:3857 metres,
        // but that snaps to 0.001 unit ≈ 111 m in EPSG:4326, collapsing the
        // corners of a small iModel bbox polygon to the same coordinate and
        // producing zero-length segments that LineMerge drops entirely.
        var reader = new WKTReader();
        var parsed = reader.Read(polygonWkt.Trim())
                     ?? throw new InvalidOperationException("WKT reader returned null.");

        var polygon = parsed switch
        {
            Polygon p => p,
            MultiPolygon mp => (Polygon)mp.GetGeometryN(0),
            _ => throw new InvalidOperationException(
                                   $"Expected POLYGON, got {parsed.GeometryType}.")
        };

        var ring = polygon.ExteriorRing.Coordinates;
        int n = ring.Length - 1; // unique vertices (ring[0] == ring[last])

        // Build WKT string directly — no GeometryFactory, no precision snapping.
        // G17 preserves the full double round-trip value.
        var segs = new string[n];
        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            segs[i] = FormattableString.Invariant(
                $"({ring[i].X:G17} {ring[i].Y:G17}, {ring[next].X:G17} {ring[next].Y:G17})");
        }
        var wkt = $"MULTILINESTRING ({string.Join(", ", segs)})";

        Console.WriteLine($"  Ring vertices          : {n}");
        Console.WriteLine($"  Boundary segments      : {segs.Length}");

        if (!string.IsNullOrEmpty(outputPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllText(outputPath, wkt);
            Console.WriteLine($"  Saved boundary MLINE   : {outputPath}");
        }

        return wkt;
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  CRS helper — EPSG:3857 Web Mercator → EPSG:4326 geographic
    //  Used before passing a polygon to PolygonCenterlineExtractor (which
    //  expects EPSG:4326 decimal-degree coordinates).
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Transforms a WKT geometry string from EPSG:3857 (metres) to
    /// EPSG:4326 (decimal degrees) using the standard Web Mercator inverse
    /// formulas. Works for POLYGON, MULTIPOLYGON, LINESTRING, etc.
    /// </summary>
    public static string TransformWkt3857To4326(string wkt3857)
    {
#pragma warning disable CS0618
        var reader = new WKTReader(Gf);       // Gf is SRID 3857
#pragma warning restore CS0618
        var geom = reader.Read(wkt3857.Trim())
                   ?? throw new InvalidOperationException("WKT reader returned null for 3857 input.");

        geom.Apply(new WebMercatorToWgs84Filter());
        geom.GeometryChanged();

        // Write without SRID prefix (PolygonCenterlineExtractor expects plain WKT)
        return new WKTWriter().Write(geom);
    }

    /// <summary>
    /// Calculate geodetic distance (Haversine formula) for a LINESTRING in EPSG:4326 (WGS84 degrees).
    /// </summary>
    /// <param name="lineString">LINESTRING geometry with coordinates in degrees (lon, lat)</param>
    /// <returns>Total distance in kilometers</returns>
    private static double CalculateGeodesticLength(LineString lineString)
    {
        const double EarthRadiusKm = 6371.0;
        const double DegreesToRadians = Math.PI / 180.0;

        double totalDistanceKm = 0.0;
        var coords = lineString.Coordinates;

        for (int i = 0; i < coords.Length - 1; i++)
        {
            double lon1 = coords[i].X * DegreesToRadians;
            double lat1 = coords[i].Y * DegreesToRadians;
            double lon2 = coords[i + 1].X * DegreesToRadians;
            double lat2 = coords[i + 1].Y * DegreesToRadians;

            double dLon = lon2 - lon1;
            double dLat = lat2 - lat1;

            // Haversine formula
            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                       Math.Cos(lat1) * Math.Cos(lat2) *
                       Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            double c = 2 * Math.Asin(Math.Sqrt(a));
            totalDistanceKm += EarthRadiusKm * c;
        }

        return totalDistanceKm;
    }

    /// <summary>NTS coordinate-sequence filter that converts EPSG:3857 → EPSG:4326 in-place.</summary>
    private sealed class WebMercatorToWgs84Filter : NetTopologySuite.Geometries.ICoordinateSequenceFilter
    {
        private const double R = 20037508.342789244;

        public bool Done => false;
        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            double x = seq.GetX(i);
            double y = seq.GetY(i);
            seq.SetOrdinate(i, Ordinate.X, x / R * 180.0);
            seq.SetOrdinate(i, Ordinate.Y,
                Math.Atan(Math.Exp(y / R * Math.PI)) * 360.0 / Math.PI - 90.0);
        }
    }
}
