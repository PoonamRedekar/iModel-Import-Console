using Dapper;
using Npgsql;
using iModelImportConsole.Config;

namespace iModelImportConsole.Services;

/// <summary>
/// Reads property mappings from Core DB and writes staged data to Staging DB.
/// </summary>
public class CoreDbService
{
    private readonly string _coreConnectionString;
    private readonly string _stagingConnectionString;

    public CoreDbService(DatabaseConfig dbConfig)
    {
        _coreConnectionString = dbConfig.CoreDb;
        _stagingConnectionString = dbConfig.StagingDb;
    }

    // ─── Core DB reads ───

    /// <summary>
    /// Find data segments for the given iTwin that match a specific iModel class name in metadata.
    /// </summary>
    public async Task<DataSegmentInfo?> FindDataSegmentByClassNameAsync(Guid iTwinId, string className)
    {
        await using var conn = new NpgsqlConnection(_coreConnectionString);
        var sql = @"
            SELECT ds.id AS Id, ds.name AS Name, ds.display_label AS DisplayLabel,
                   ds.feature_type_id AS FeatureTypeId, ds.metadata AS Metadata,
                   ds.data_source_type_id AS DataSourceTypeId
            FROM data_segments ds
            WHERE ds.itwin_id = @iTwinId
              AND ds.metadata::jsonb->>'className' = @ClassName
            LIMIT 1";

        // Try exact match first
        var result = await conn.QueryFirstOrDefaultAsync<DataSegmentInfo>(sql, new { iTwinId, ClassName = className });
        if (result != null) return result;

        // Try with decoded backslashes: Bearing__x005C__Bearing → Bearing\Bearing
        var decoded = className.Replace("__x005C__", "\\");
        if (decoded != className)
        {
            result = await conn.QueryFirstOrDefaultAsync<DataSegmentInfo>(sql, new { iTwinId, ClassName = decoded });
            if (result != null) return result;
        }

        // Try last segment only: Supports__x005C__Pier__x005C__Pier_concrete_piles → Pier_concrete_piles
        var lastSegment = decoded.Contains('\\') ? decoded.Split('\\').Last() : null;
        if (!string.IsNullOrEmpty(lastSegment))
        {
            result = await conn.QueryFirstOrDefaultAsync<DataSegmentInfo>(sql, new { iTwinId, ClassName = lastSegment });
            if (result != null) return result;
        }

        return null;
    }

    /// <summary>
    /// Get all data segments for the given iTwin that have an iModel class name in their metadata.
    /// </summary>
    public async Task<List<DataSegmentInfo>> GetAllDataSegmentsAsync(Guid iTwinId)
    {
        await using var conn = new NpgsqlConnection(_coreConnectionString);
        var sql = @"
            SELECT ds.id AS Id, ds.name AS Name, ds.display_label AS DisplayLabel,
                   ds.feature_type_id AS FeatureTypeId, ds.metadata AS Metadata,
                   ds.data_source_type_id AS DataSourceTypeId
            FROM data_segments ds
            WHERE ds.itwin_id = @iTwinId
              AND ds.metadata IS NOT NULL
              AND ds.metadata::jsonb->>'className' IS NOT NULL
            ORDER BY ds.name";
        return (await conn.QueryAsync<DataSegmentInfo>(sql, new { iTwinId })).ToList();
    }

    /// <summary>
    /// Get all data segment properties for a segment.
    /// </summary>
    public async Task<List<DataSegmentPropertyInfo>> GetSegmentPropertiesAsync(Guid iTwinId, Guid dataSegmentId)
    {
        await using var conn = new NpgsqlConnection(_coreConnectionString);
        var sql = @"
            SELECT id AS Id, name AS Name, data_segment_id AS DataSegmentId,
                   sequence AS Sequence, is_geometry AS IsGeometry
            FROM data_segment_properties
            WHERE itwin_id = @iTwinId AND data_segment_id = @DataSegmentId
            ORDER BY sequence";
        return (await conn.QueryAsync<DataSegmentPropertyInfo>(sql, new { iTwinId, DataSegmentId = dataSegmentId })).ToList();
    }

    /// <summary>
    /// Get all property mappings for a segment.
    /// </summary>
    public async Task<List<PropertyMappingInfo>> GetPropertyMappingsAsync(Guid iTwinId, Guid dataSegmentId)
    {
        await using var conn = new NpgsqlConnection(_coreConnectionString);
        var sql = @"
            SELECT m.id AS Id, m.target_property_id AS TargetPropertyId,
                   m.data_segment_id AS DataSegmentId, m.data_segment_property_id AS DataSegmentPropertyId,
                   m.default_value AS DefaultValue, m.duplicate_detection AS DuplicateDetection,
                   m.use_current_date AS UseCurrentDate, m.formula AS Formula
            FROM data_segment_property_mappings m
            WHERE m.itwin_id = @iTwinId AND m.data_segment_id = @DataSegmentId";
        return (await conn.QueryAsync<PropertyMappingInfo>(sql, new { iTwinId, DataSegmentId = dataSegmentId })).ToList();
    }

    /// <summary>
    /// Get the feature type submission for a segment's feature type.
    /// </summary>
    public async Task<FeatureTypeSubmissionInfo?> GetFeatureTypeSubmissionAsync(Guid iTwinId, Guid featureTypeId)
    {
        await using var conn = new NpgsqlConnection(_coreConnectionString);
        var sql = @"
            SELECT fts.id AS Id, fts.data_template_submission_id AS DataTemplateSubmissionId,
                   fts.feature_type_id AS FeatureTypeId, fts.status AS Status, fts.bucket_id AS BucketId
            FROM feature_type_submissions fts
            WHERE fts.itwin_id = @iTwinId AND fts.feature_type_id = @FeatureTypeId
            LIMIT 1";
        return await conn.QueryFirstOrDefaultAsync<FeatureTypeSubmissionInfo>(sql, new { iTwinId, FeatureTypeId = featureTypeId });
    }

    /// <summary>
    /// Get the data template for a feature type (via feature_type → data_template).
    /// </summary>
    public async Task<DataTemplateInfo?> GetDataTemplateForFeatureTypeAsync(Guid iTwinId, Guid featureTypeId)
    {
        await using var conn = new NpgsqlConnection(_coreConnectionString);
        var sql = @"
            SELECT dt.id AS Id, dt.name AS Name, dt.display_label AS DisplayLabel, dt.disabled AS Disabled
            FROM data_templates dt
            JOIN feature_types ft ON ft.data_template_id = dt.id AND ft.itwin_id = dt.itwin_id
            WHERE dt.itwin_id = @iTwinId AND ft.id = @FeatureTypeId
            LIMIT 1";
        return await conn.QueryFirstOrDefaultAsync<DataTemplateInfo>(sql, new { iTwinId, FeatureTypeId = featureTypeId });
    }

    /// <summary>
    /// Get feature type details including target_feature_type_id.
    /// </summary>
    public async Task<FeatureTypeInfo?> GetFeatureTypeAsync(Guid iTwinId, Guid featureTypeId)
    {
        await using var conn = new NpgsqlConnection(_coreConnectionString);
        var sql = @"
            SELECT id AS Id, name AS Name, display_label AS DisplayLabel,
                   target_service AS TargetService, target_feature_type_id AS TargetFeatureTypeId
            FROM feature_types
            WHERE itwin_id = @ITwinId AND id = @FeatureTypeId
            LIMIT 1";
        return await conn.QueryFirstOrDefaultAsync<FeatureTypeInfo>(sql, new { ITwinId = iTwinId, FeatureTypeId = featureTypeId });
    }

    /// <summary>
    /// Get the latest data template submission for a template.
    /// </summary>
    public async Task<DataTemplateSubmissionInfo?> GetDataTemplateSubmissionAsync(Guid iTwinId, Guid dataTemplateId)
    {
        await using var conn = new NpgsqlConnection(_coreConnectionString);
        var sql = @"
            SELECT id AS Id, name AS Name, display_label AS DisplayLabel, data_template_id AS DataTemplateId, status AS Status
            FROM data_template_submissions
            WHERE itwin_id = @iTwinId AND data_template_id = @DataTemplateId
            LIMIT 1";
        return await conn.QueryFirstOrDefaultAsync<DataTemplateSubmissionInfo>(sql, new { iTwinId, DataTemplateId = dataTemplateId });
    }

    // ─── Staging DB writes ───

    /// <summary>
    /// Insert a staging feature and return its ID.
    /// </summary>
    public async Task<Guid> InsertStagingFeatureAsync(Guid iTwinId, Guid featureTypeSubmissionId, short bucketId)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        var id = Guid.NewGuid();
        var sql = @"
            INSERT INTO staging_import_features (id, itwin_id, feature_type_submission_id, status, system_recommendation, bucket_id)
            VALUES (@Id, @ITwinId, @FeatureTypeSubmissionId, 'NEW', 'NEW', @BucketId)";
        await conn.ExecuteAsync(sql, new { Id = id, ITwinId = iTwinId, FeatureTypeSubmissionId = featureTypeSubmissionId, BucketId = bucketId });
        return id;
    }

    /// <summary>
    /// Insert a staging feature property.
    /// </summary>
    public async Task InsertStagingFeaturePropertyAsync(Guid iTwinId, Guid featureId, Guid targetPropertyId, short bucketId, string? sourceValue, string? finalValue)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        var id = Guid.NewGuid();
        var sql = @"
            INSERT INTO staging_import_feature_properties (id, itwin_id, feature_id, target_property_id, source_value, final_value, bucket_id)
            VALUES (@Id, @ITwinId, @FeatureId, @TargetPropertyId, @SourceValue, @FinalValue, @BucketId)";
        await conn.ExecuteAsync(sql, new
        {
            Id = id,
            ITwinId = iTwinId,
            FeatureId = featureId,
            TargetPropertyId = targetPropertyId,
            SourceValue = sourceValue,
            FinalValue = finalValue,
            BucketId = bucketId
        });
    }

    /// <summary>
    /// Insert a staging feature geometry into staging_import_feature_geometries.
    /// geometryType must be 'POINT', 'LINE', or 'POLYGON' (check constraint).
    /// wkt is a WKT string e.g. "POINT(lon lat alt)" or "POLYGON((lon1 lat1, ...))"
    /// </summary>
    public async Task InsertStagingFeatureGeometryAsync(
        Guid iTwinId, Guid featureId, short bucketId,
        string geometryType, string wkt)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        var id = Guid.NewGuid();
        var sql = @"
            INSERT INTO staging_import_feature_geometries
                (id, itwin_id, feature_id, geometry_type, source_geometry, bucket_id)
            VALUES
                (@Id, @ITwinId, @FeatureId, @GeometryType,
                 ST_SetSRID(ST_GeomFromText(@Wkt), 4326),
                 @BucketId)";
        await conn.ExecuteAsync(sql, new
        {
            Id = id,
            ITwinId = iTwinId,
            FeatureId = featureId,
            GeometryType = geometryType,
            Wkt = wkt,
            BucketId = bucketId
        });
    }

    /// <summary>
    /// Insert a staging feature geometry, automatically transforming from     
    /// <paramref name="fromSrid"/> → EPSG:4326 via PostGIS ST_Transform.      
    /// Use this when the source WKT is in EPSG:3857 (Web Mercator, metres).   
    /// Supports POLYGON, LINESTRING, and MULTILINESTRING WKT.
    /// </summary>
    public async Task InsertStagingFeatureGeometryTransformAsync(
        Guid iTwinId, Guid featureId, short bucketId,
        string geometryType, string wkt, int fromSrid = 3857)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        var id = Guid.NewGuid();
        var sql = @"
            INSERT INTO staging_import_feature_geometries
                (id, itwin_id, feature_id, geometry_type, source_geometry, bucket_id)
            VALUES
                (@Id, @ITwinId, @FeatureId, @GeometryType,
                 ST_Transform(ST_SetSRID(ST_GeomFromText(@Wkt), @FromSrid), 4326),
                 @BucketId)";
        await conn.ExecuteAsync(sql, new
        {
            Id = id,
            ITwinId = iTwinId,
            FeatureId = featureId,
            GeometryType = geometryType,
            Wkt = wkt,
            FromSrid = fromSrid,
            BucketId = bucketId
        });
    }

    /// <summary>
    /// Builds a concave hull POLYGON from a point cloud using PostGIS
    /// <c>ST_ConcaveHull(ST_Collect(points), targetPercent)</c> and returns its WKT.
    /// <para>
    /// Use this after <see cref="RpcIModelService.ExportGraphicsAsync"/> to convert
    /// a BRep mesh point cloud into a proper 2D footprint polygon.
    /// </para>
    /// </summary>
    /// <param name="pointsWgs84">
    ///   List of (Longitude, Latitude) pairs in EPSG:4326 (already WGS84-converted).
    /// </param>
    /// <param name="targetPercent">
    ///   Concaveness: 1.0 = convex hull; 0.9 = 10% concave; 0.7 = tightly wrapped.
    ///   Default 0.9 — good balance between accuracy and robustness.
    /// </param>
    /// <returns>WKT POLYGON in EPSG:4326, or null if fewer than 3 points supplied.</returns>
    public async Task<string?> ComputeConcaveHullAsync(
        IReadOnlyList<(double Lon, double Lat)> pointsWgs84,
        double targetPercent = 0.9)
    {
        if (pointsWgs84.Count < 3) return null;

        await using var conn = new NpgsqlConnection(_stagingConnectionString);

        // Build a VALUES list: ST_Collect(ARRAY[ST_MakePoint(lon,lat), ...])
        // Use a parameterised unnest to avoid huge SQL strings for large meshes.
        var lons = pointsWgs84.Select(p => p.Lon).ToArray();
        var lats = pointsWgs84.Select(p => p.Lat).ToArray();

        const string sql = @"
            SELECT ST_AsText(
                ST_ConcaveHull(
                    ST_Collect(
                        ARRAY(
                            SELECT ST_MakePoint(lon, lat)
                            FROM unnest(@Lons, @Lats) AS t(lon, lat)
                        )
                    ),
                    @TargetPercent
                )
            )";

        return await conn.ExecuteScalarAsync<string>(sql,
            new { Lons = lons, Lats = lats, TargetPercent = targetPercent },
            commandTimeout: 60);
    }

    /// <summary>
    /// Full pipeline for a BRep element's tessellated point cloud:
    ///   1. Build concave hull POLYGON via <see cref="ComputeConcaveHullAsync"/>.
    ///   2. Compute medial axis via <c>CG_ApproximateMedialAxis</c> / <c>ST_ApproximateMedialAxis</c>.
    ///   3. Run BFS longest-path via <see cref="LinestringSpineExtractor.ExtractSpineFromMultilineWkt"/>.
    /// </summary>
    /// <param name="pointsWgs84">WGS84 (lon, lat) pairs from exportGraphics.</param>
    /// <param name="sfcFunc">PostGIS function name from <see cref="EnsureSfcgalAsync"/>.</param>
    /// <param name="pruneMinLength">Minimum branch length in degrees to keep (default 0.005° ≈ 550 m).</param>
    /// <returns>
    ///   (HullWkt, SpineWkt, Summary) — hull polygon + spine LINESTRING both in EPSG:4326,
    ///   or (null, null, reason) when the point cloud is too small or degenerate.
    /// </returns>
    public async Task<(string? HullWkt, string? SpineWkt, string Summary)>
        ComputeSpineFromPointCloudAsync(
            IReadOnlyList<(double Lon, double Lat)> pointsWgs84,
            string sfcFunc,
            double pruneMinLength = 0.005)
    {
        if (pointsWgs84.Count < 3)
            return (null, null, $"Too few points ({pointsWgs84.Count}) for hull");

        // Step 1 — concave hull polygon
        var hullWkt = await ComputeConcaveHullAsync(pointsWgs84, targetPercent: 0.9);
        if (string.IsNullOrEmpty(hullWkt))
            return (null, null, "ST_ConcaveHull returned NULL");

        // Step 2 — medial axis (straight skeleton) via PostGIS SFCGAL
        var medialRaw = await ComputeMedialAxisFromWktAsync(hullWkt, sfcFunc, fromSrid: 4326);
        if (string.IsNullOrEmpty(medialRaw))
            return (hullWkt, null, "Medial axis returned NULL");

        // Step 3 — BFS longest-path spine
        var (summary, spineWkt) = LinestringSpineExtractor.ExtractSpineFromMultilineWkt(
            medialRaw, srid: 4326, keyPrecision: 8,
            pruneMinLength: pruneMinLength, simplifyTolerance: 0);

        return (hullWkt, spineWkt, summary);
    }

    /// <summary>
    /// Checks if the postgis_sfcgal extension is installed on the staging DB.
    /// If not installed, attempts to CREATE EXTENSION postgis_sfcgal.
    /// Returns (IsInstalled, FunctionName) where FunctionName is the callable variant.
    /// </summary>
    public async Task<(bool IsInstalled, string FunctionName)> EnsureSfcgalAsync()
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);

        // Check extension
        var extInstalled = await conn.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS (
                SELECT 1 FROM pg_extension WHERE extname = 'postgis_sfcgal'
            )");

        if (!extInstalled)
        {
            Console.WriteLine("  [SFCGAL] postgis_sfcgal extension not found — attempting CREATE EXTENSION...");
            try
            {
                await conn.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS postgis_sfcgal");
                Console.WriteLine("  [SFCGAL] Extension created successfully.");
                extInstalled = true;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "postgis_sfcgal extension is not installed and could not be created automatically. " +
                    "Ask your DBA to run:  CREATE EXTENSION postgis_sfcgal;\n" +
                    $"Details: {ex.Message}");
            }
        }
        else
        {
            Console.WriteLine("  [SFCGAL] postgis_sfcgal extension is installed ✓");
        }

        // Prefer CG_ (PostGIS 3.5+), fall back to ST_ (PostGIS 2.2–3.4)
        var hasCg = await conn.ExecuteScalarAsync<bool>(@"
            SELECT EXISTS (
                SELECT 1 FROM pg_proc p
                JOIN pg_namespace n ON n.oid = p.pronamespace
                WHERE p.proname = 'cg_approximatemedialaxis'
            )");

        var funcName = hasCg ? "CG_ApproximateMedialAxis" : "ST_ApproximateMedialAxis";
        Console.WriteLine($"  [SFCGAL] Using function : {funcName}");
        return (extInstalled, funcName);
    }

    /// <summary>
    /// Computes the medial axis by passing the polygon WKT directly to PostGIS.
    /// Use this when the polygon has NOT yet been inserted into the staging DB.
    /// Input WKT must be a POLYGON in <paramref name="fromSrid"/> (default 4326).
    /// Returns the medial axis as WKT in EPSG:4326.
    /// </summary>
    public async Task<string> ComputeMedialAxisFromWktAsync(string polygonWkt, string funcName, int fromSrid = 4326)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        var sql = $@"
            SELECT ST_AsText(
                ST_Transform(
                    {funcName}(ST_Transform(ST_SetSRID(ST_GeomFromText(@Wkt), @FromSrid), 3857)),
                    4326
                )
            )";
        var result = await conn.ExecuteScalarAsync<string>(sql,
            new { Wkt = polygonWkt, FromSrid = fromSrid },
            commandTimeout: 300);

        return result ?? throw new InvalidOperationException(
            $"{funcName} returned NULL — the polygon may be invalid (check ST_IsValid).");
    }

    /// <summary>
    /// Computes the medial axis using the polygon geometry that is ALREADY stored
    /// in staging_import_feature_geometries (by featureId).
    /// PostGIS reads the geometry directly — no WKT round-trip over the wire.
    /// Returns the medial axis as WKT in EPSG:4326.
    /// </summary>
    public async Task<string> ComputeMedialAxisFromFeatureAsync(Guid featureId, string funcName)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        // source_geometry is stored as EPSG:4326 — transform to 3857 for SFCGAL (works in metres)
        // then transform result back so caller gets 4326 WKT consistent with WKT-based variant
        var sql = $@"
            SELECT ST_AsText(
                ST_Transform(
                    {funcName}(ST_Transform(source_geometry, 3857)),
                    4326
                )
            )
            FROM staging_import_feature_geometries
            WHERE feature_id = @FeatureId
            LIMIT 1";
        var result = await conn.ExecuteScalarAsync<string>(sql,
            new { FeatureId = featureId },
            commandTimeout: 300);

        return result ?? throw new InvalidOperationException(
            $"{funcName} returned NULL for feature {featureId}. " +
            "The polygon may be invalid — check with ST_IsValid().");
    }

    /// <summary>
    /// Queries a staged geometry back from the DB and returns validity/size info.
    /// Useful to verify a geometry was inserted correctly.
    /// Returns: (IsValid, NumPoints, LengthMetres, WktPreview)
    /// </summary>
    public async Task<(bool IsValid, int NumPoints, double LengthM, string WktPreview)>
        GetFeatureGeometrySummaryAsync(Guid featureId)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        const string sql = @"
            SELECT ST_IsValid(source_geometry)                        AS is_valid,
                   ST_NPoints(source_geometry)                        AS num_points,
                   ST_Length(ST_Transform(source_geometry, 3857))     AS length_m,
                   left(ST_AsText(source_geometry), 120)              AS wkt_preview
            FROM staging_import_feature_geometries
            WHERE feature_id = @FeatureId
            LIMIT 1";
        var row = await conn.QueryFirstOrDefaultAsync(sql, new { FeatureId = featureId });
        if (row == null)
            return (false, 0, 0.0, "NOT FOUND IN DB");
        return ((bool)row.is_valid,
                (int)row.num_points,
                (double)row.length_m,
                (string)(row.wkt_preview ?? ""));
    }

    // ─── Staging DB reads ───

    /// <summary>
    /// Get all staged features for a submission.
    /// </summary>
    public async Task<List<StagedFeatureInfo>> GetStagedFeaturesAsync(Guid iTwinId, Guid featureTypeSubmissionId)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        var sql = @"
            SELECT id AS Id, feature_type_submission_id AS FeatureTypeSubmissionId, status AS Status,
                   system_recommendation AS SystemRecommendation
            FROM staging_import_features
            WHERE itwin_id = @ITwinId AND feature_type_submission_id = @FeatureTypeSubmissionId
            ORDER BY id";
        return (await conn.QueryAsync<StagedFeatureInfo>(sql, new { iTwinId, FeatureTypeSubmissionId = featureTypeSubmissionId })).ToList();
    }

    /// <summary>
    /// Get staged feature properties.
    /// </summary>
    public async Task<List<StagedFeaturePropertyInfo>> GetStagedFeaturePropertiesAsync(Guid iTwinId, Guid featureId)
    {
        await using var conn = new NpgsqlConnection(_stagingConnectionString);
        var sql = @"
            SELECT id AS Id, feature_id AS FeatureId, target_property_id AS TargetPropertyId,
                   source_value AS SourceValue, final_value AS FinalValue
            FROM staging_import_feature_properties
            WHERE itwin_id = @ITwinId AND feature_id = @FeatureId";
        return (await conn.QueryAsync<StagedFeaturePropertyInfo>(sql, new { iTwinId, FeatureId = featureId })).ToList();
    }
}

// ─── DTOs ───

public record FeatureTypeInfo
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DisplayLabel { get; init; } = string.Empty;
    public string TargetService { get; init; } = string.Empty;
    public string TargetFeatureTypeId { get; init; } = string.Empty;
}

public record DataTemplateInfo
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DisplayLabel { get; init; } = string.Empty;
    public bool Disabled { get; init; }
}

public record DataTemplateSubmissionInfo
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DisplayLabel { get; init; } = string.Empty;
    public Guid DataTemplateId { get; init; }
    public string Status { get; init; } = string.Empty;
}

public record DataSegmentInfo
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DisplayLabel { get; init; } = string.Empty;
    public Guid FeatureTypeId { get; init; }
    public string? Metadata { get; init; }
    public Guid DataSourceTypeId { get; init; }
}

public record DataSegmentPropertyInfo
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public Guid DataSegmentId { get; init; }
    public int Sequence { get; init; }
    public bool IsGeometry { get; init; }
}

public record PropertyMappingInfo
{
    public Guid Id { get; init; }
    public Guid TargetPropertyId { get; init; }
    public Guid DataSegmentId { get; init; }
    public Guid DataSegmentPropertyId { get; init; }
    public string? DefaultValue { get; init; }
    public bool DuplicateDetection { get; init; }
    public bool UseCurrentDate { get; init; }
    public string? Formula { get; init; }
}

public record FeatureTypeSubmissionInfo
{
    public Guid Id { get; init; }
    public Guid DataTemplateSubmissionId { get; init; }
    public Guid FeatureTypeId { get; init; }
    public string Status { get; init; } = string.Empty;
    public short BucketId { get; init; }
}

public record StagedFeatureInfo
{
    public Guid Id { get; init; }
    public Guid FeatureTypeSubmissionId { get; init; }
    public string Status { get; init; } = string.Empty;
    public string SystemRecommendation { get; init; } = string.Empty;
}

public record StagedFeaturePropertyInfo
{
    public Guid Id { get; init; }
    public Guid FeatureId { get; init; }
    public Guid TargetPropertyId { get; init; }
    public string? SourceValue { get; init; }
    public string? FinalValue { get; init; }
}
