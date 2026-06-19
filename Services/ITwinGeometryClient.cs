using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace iModelImportConsole.Services;

/// <summary>
/// Thin HTTP client for the local iTwin.js geometry service (the <c>itwinjs-geometry-extractor</c>
/// Node app running <c>npm run serve</c>).
///
/// .NET has no Bentley geometry kernel, so it cannot turn a B-Rep into a mesh. The Node service
/// opens a read-only checkpoint once and tessellates B-Reps with the native kernel; this client
/// POSTs element ids (or a class + limit) and receives the COMPLETE facetted geometry as JSON
/// (iModel-JSON IndexedPolyface: point[], pointIndex[], normal[], param[]).
///
/// Usage:
/// <code>
///   using var geom = new ITwinGeometryClient(); // defaults to http://localhost:3001
///   if (!await geom.IsHealthyAsync(ct)) { /* start the Node service first */ }
///   var result = await geom.GetGeometryByIdsAsync(new[] { "0x2000000032b", "0x2000000046a" }, 0.01, ct);
///   foreach (var el in result.Elements)
///       Console.WriteLine($"{el.ElementId}: {el.Meshes.TotalTriangles} triangles");
/// </code>
/// </summary>
public sealed class ITwinGeometryClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Create a client pointed at the geometry service.
    /// </summary>
    /// <param name="baseUrl">Service base URL. Default <c>http://localhost:3001</c>.</param>
    /// <param name="timeout">Request timeout. Default 5 minutes (tessellation of many elements can be slow).</param>
    public ITwinGeometryClient(string baseUrl = "http://localhost:3001", TimeSpan? timeout = null)
    {
        _http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = timeout ?? TimeSpan.FromMinutes(5),
        };
        _ownsHttp = true;
    }

    /// <summary>
    /// Create a client over a caller-supplied <see cref="HttpClient"/> (e.g. from IHttpClientFactory).
    /// The supplied client is NOT disposed by this wrapper.
    /// </summary>
    public ITwinGeometryClient(HttpClient httpClient)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttp = false;
    }

    /// <summary>Returns true if the service responds to <c>GET /health</c>.</summary>
    public async Task<bool> IsHealthyAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync("/health", ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Fetch service/iModel status from <c>GET /health</c> (null if unreachable).</summary>
    public async Task<HealthResponse?> GetHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync("/health", ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<HealthResponse>(JsonOptions, ct);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Fetch complete geometry for the given element ids (hex like <c>0x2000000032b</c> or decimal).
    /// </summary>
    /// <param name="elementIds">Element ids to tessellate.</param>
    /// <param name="chordTolerance">Max distance (metres) from a facet to the true surface. Smaller = more triangles.</param>
    public async Task<GeometryResponse> GetGeometryByIdsAsync(
        IEnumerable<string> elementIds,
        double chordTolerance = 0.01,
        CancellationToken ct = default)
    {
        var ids = elementIds?.ToArray() ?? Array.Empty<string>();
        if (ids.Length == 0)
            throw new ArgumentException("At least one element id is required.", nameof(elementIds));

        return await PostAsync(new GeometryRequest { Ids = ids, Tol = chordTolerance }, ct);
    }

    /// <summary>
    /// Fetch complete geometry for up to <paramref name="limit"/> elements of an ECClass
    /// (e.g. <c>"CivilDesignerProductsDynamic:Deck__x005C__Deck"</c> or just <c>"Deck"</c>).
    /// </summary>
    public async Task<GeometryResponse> GetGeometryByClassAsync(
        string className,
        int limit = 25,
        double chordTolerance = 0.01,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(className))
            throw new ArgumentException("Class name is required.", nameof(className));

        return await PostAsync(
            new GeometryRequest { Class = className, Limit = limit, Tol = chordTolerance }, ct);
    }

    /// <summary>
    /// Fetch geometry for a class from a SPECIFIC iModel (validation / other-iModel workflows).
    /// When <paramref name="target"/> is null the service uses its default (warm) iModel.
    /// </summary>
    public async Task<GeometryResponse> GetGeometryByClassAsync(
        string className,
        ImodelTarget? target,
        int limit = 25,
        double chordTolerance = 0.01,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(className))
            throw new ArgumentException("Class name is required.", nameof(className));

        return await PostAsync(new GeometryRequest
        {
            Class = className,
            Limit = limit,
            Tol = chordTolerance,
            ITwinId = target?.ITwinId,
            IModelId = target?.IModelId,
            ChangesetId = target?.ChangesetId,
        }, ct);
    }

    /// <summary>
    /// Discover GeometricElement3d ECClasses (with instance counts) in an iModel, optionally
    /// filtered to those whose name contains <paramref name="contains"/> (case-insensitive).
    /// When <paramref name="target"/> is null the service uses its default (warm) iModel.
    /// </summary>
    public async Task<ClassesResponse> GetClassesAsync(
        string? contains = null,
        ImodelTarget? target = null,
        CancellationToken ct = default)
    {
        var request = new GeometryRequest
        {
            Contains = contains,
            ITwinId = target?.ITwinId,
            IModelId = target?.IModelId,
            ChangesetId = target?.ChangesetId,
        };
        using var resp = await _http.PostAsJsonAsync("/classes", request, JsonOptions, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"Geometry service /classes returned {(int)resp.StatusCode} {resp.StatusCode}: {err}");
        }
        var result = await resp.Content.ReadFromJsonAsync<ClassesResponse>(JsonOptions, ct);
        return result ?? new ClassesResponse();
    }

    private async Task<GeometryResponse> PostAsync(GeometryRequest request, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync("/geometry", request, JsonOptions, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"Geometry service returned {(int)resp.StatusCode} {resp.StatusCode}: {err}");
        }

        var result = await resp.Content.ReadFromJsonAsync<GeometryResponse>(JsonOptions, ct);
        return result ?? new GeometryResponse();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Request / response DTOs (mirror the Node service JSON contract)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Request body for <c>POST /geometry</c>. Supply either <see cref="Ids"/> or <see cref="Class"/>.</summary>
public sealed class GeometryRequest
{
    [JsonPropertyName("ids")]
    public string[]? Ids { get; set; }

    [JsonPropertyName("class")]
    public string? Class { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("tol")]
    public double? Tol { get; set; }

    // ── Optional iModel TARGET override (validation / other-iModel workflows) ──
    // When omitted the service uses its default (warm) iModel.
    [JsonPropertyName("iTwinId")]
    public string? ITwinId { get; set; }

    [JsonPropertyName("iModelId")]
    public string? IModelId { get; set; }

    [JsonPropertyName("changesetId")]
    public string? ChangesetId { get; set; }

    /// <summary>For <c>POST /classes</c>: case-insensitive substring filter on the ECClass name.</summary>
    [JsonPropertyName("contains")]
    public string? Contains { get; set; }
}

/// <summary>Identifies a specific iModel to extract from (for validation / other-iModel runs).
/// <see cref="ChangesetId"/> may be null to use the latest changeset.</summary>
public sealed class ImodelTarget
{
    public string ITwinId { get; set; } = "";
    public string IModelId { get; set; } = "";
    public string? ChangesetId { get; set; }

    public ImodelTarget() { }
    public ImodelTarget(string iTwinId, string iModelId, string? changesetId = null)
    {
        ITwinId = iTwinId;
        IModelId = iModelId;
        ChangesetId = changesetId;
    }
}

/// <summary>Response from <c>POST /classes</c>.</summary>
public sealed class ClassesResponse
{
    public string ITwinId { get; set; } = "";
    public string IModelId { get; set; } = "";
    public string Changeset { get; set; } = "";
    public int Count { get; set; }
    public List<ClassCount> Classes { get; set; } = new();
}

/// <summary>One ECClass and its GeometricElement3d instance count.</summary>
public sealed class ClassCount
{
    [JsonPropertyName("className")]
    public string ClassName { get; set; } = "";

    [JsonPropertyName("count")]
    public int Count { get; set; }
}

/// <summary>Response from <c>GET /health</c>.</summary>
public sealed class HealthResponse
{
    public string Status { get; set; } = "";
    public string Env { get; set; } = "";
    public string ITwinId { get; set; } = "";
    public string IModelId { get; set; } = "";
    public string Changeset { get; set; } = "";
}

/// <summary>Response from <c>POST /geometry</c>.</summary>
public sealed class GeometryResponse
{
    /// <summary>Number of elements returned.</summary>
    public int Count { get; set; }

    /// <summary>Server-side tessellation time in milliseconds.</summary>
    public long ElapsedMs { get; set; }

    /// <summary>Chord tolerance (metres) used for tessellation.</summary>
    public double ChordTolerance { get; set; }

    public List<ElementGeometry> Elements { get; set; } = new();
}

/// <summary>Complete geometry for a single element.</summary>
public sealed class ElementGeometry
{
    public string ElementId { get; set; } = "";
    public string ClassFullName { get; set; } = "";
    public string? UserLabel { get; set; }
    public string Category { get; set; } = "";
    public string Model { get; set; } = "";

    /// <summary>Placement (origin, angles, bbox) as raw JSON — shape varies by element.</summary>
    public JsonElement Placement { get; set; }

    public GeometryStreamSummary GeometryStreamSummary { get; set; } = new();
    public MeshCollection Meshes { get; set; } = new();
    public LineCollection Lines { get; set; } = new();
    public List<PartReference> PartReferences { get; set; } = new();
}

public sealed class GeometryStreamSummary
{
    public int EntryCount { get; set; }
    public List<string> EntryTypes { get; set; } = new();
}

/// <summary>The facetted surface meshes for an element.</summary>
public sealed class MeshCollection
{
    public int Count { get; set; }
    public int TotalPoints { get; set; }
    public int TotalTriangles { get; set; }
    public double ChordTolerance { get; set; }
    public List<MeshPolyface> Polyfaces { get; set; } = new();
}

/// <summary>One facetted polyface.</summary>
public sealed class MeshPolyface
{
    public int PointCount { get; set; }
    public int TriangleCount { get; set; }
    public bool IsTwoSided { get; set; }

    /// <summary>
    /// iModel-JSON IndexedPolyface. Drill in with <c>IModelJson.GetProperty("indexedMesh")</c> to read
    /// <c>point</c> (XYZ vertices), <c>pointIndex</c> (1-based, 0-terminated face loops),
    /// <c>normal</c>, and <c>param</c> (UVs).
    /// </summary>
    [JsonPropertyName("iModelJson")]
    public JsonElement IModelJson { get; set; }
}

/// <summary>Line graphics for sheet/wire bodies (usually empty for solid B-Reps).</summary>
public sealed class LineCollection
{
    public int Count { get; set; }
    public int TotalSegments { get; set; }
    public List<LineSegmentSet> Segments { get; set; } = new();
}

public sealed class LineSegmentSet
{
    public int PointCount { get; set; }
    public int SegmentCount { get; set; }

    /// <summary>XYZXYZ… world-coordinate vertices.</summary>
    public List<double> Points { get; set; } = new();

    /// <summary>Index pairs (every two indices = one segment).</summary>
    public List<int> Indices { get; set; } = new();
}

/// <summary>A referenced shared GeometryPart (its geometry is fetched separately).</summary>
public sealed class PartReference
{
    public string PartId { get; set; } = "";

    /// <summary>Row-major 4x3 instance transform, or null.</summary>
    public List<double>? Transform { get; set; }
}
