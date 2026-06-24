using System.Text.Json.Serialization;

namespace iModelImportConsole.Services.JobFramework;

// ─────────────────────────────────────────────────────────────────────────────
// Job Framework data models — C# mirror of the Node agent's contracts.ts.
// These cross the wire as JSON; [JsonPropertyName] pins the exact field names so
// the .NET client and the Node agent stay byte-for-byte compatible.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Geometry production mode requested for an import.</summary>
public static class GeometryModes
{
  public const string Point = "point";
  public const string Footprint = "2d-footprint";
  public const string None = "none";
}

/// <summary>Lifecycle state of a Job Framework job.</summary>
public static class JobStates
{
  public const string Queued = "queued";
  public const string Running = "running";
  public const string Succeeded = "succeeded";
  public const string Failed = "failed";

  public static bool IsTerminal(string? state) =>
      string.Equals(state, Succeeded, StringComparison.OrdinalIgnoreCase) ||
      string.Equals(state, Failed, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// One mapped ECClass to import plus a FLAT list of mapped source property names.
/// The agent splits these into element-level vs aspect-level using iModel metadata.
/// </summary>
public sealed record ClassSpec
{
  [JsonPropertyName("className")] public string ClassName { get; init; } = "";
  [JsonPropertyName("schema")] public string? Schema { get; init; }
  [JsonPropertyName("properties")] public List<string> Properties { get; init; } = new();
  [JsonPropertyName("aspectClasses")] public List<string> AspectClasses { get; init; } = new();
}

/// <summary>
/// Everything the Node agent needs to run an import. Produced by the .NET client from the
/// Core DB mapping; serialized into the Job Framework job parameters.
/// </summary>
public sealed record JobSpec
{
  [JsonPropertyName("jobId")] public string JobId { get; init; } = "";
  [JsonPropertyName("iTwinId")] public string ITwinId { get; init; } = "";
  [JsonPropertyName("iModelId")] public string IModelId { get; init; } = "";
  [JsonPropertyName("changesetId")] public string ChangesetId { get; init; } = "";
  [JsonPropertyName("environment")] public string Environment { get; init; } = "qa";
  [JsonPropertyName("geometryMode")] public string GeometryMode { get; init; } = GeometryModes.Point;
  [JsonPropertyName("pageSize")] public int PageSize { get; init; } = 200;
  [JsonPropertyName("chordTolerance")] public double ChordTolerance { get; init; } = 0.01;
  [JsonPropertyName("dimesStagingUrl")] public string DimesStagingUrl { get; init; } = "";
  [JsonPropertyName("jobStatusUrl")] public string? JobStatusUrl { get; init; }
  [JsonPropertyName("classes")] public List<ClassSpec> Classes { get; init; } = new();
}

/// <summary>Progress / completion event the agent reports back to the Job Framework.</summary>
public sealed record JobProgress
{
  [JsonPropertyName("jobId")] public string JobId { get; init; } = "";
  [JsonPropertyName("state")] public string State { get; init; } = JobStates.Running;
  [JsonPropertyName("className")] public string? ClassName { get; init; }
  [JsonPropertyName("processed")] public int Processed { get; init; }
  [JsonPropertyName("total")] public int Total { get; init; }
  [JsonPropertyName("page")] public int? Page { get; init; }
  [JsonPropertyName("message")] public string? Message { get; init; }
  [JsonPropertyName("error")] public string? Error { get; init; }
}

// ───────────────────────────────────────────────────────────────────────────────────────────
// Staging API contracts — C# mirror of contracts.ts (StagingBatch / StagingBatchResult).
// The Node agent POSTs a StagingBatch to the DImES staging API (or, for now, the built-in
// `dimes-stub` endpoint in this console app). DImES applies mapping and writes rows; it replies
// with a StagingBatchResult.
// ───────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Processed, geolocated geometry for one feature (WGS84 / EPSG:4326).</summary>
public sealed record FeatureGeometry
{
  /// <summary>ARS-compatible geometry kind: POINT | LINE | MULTILINE | POLYGON.</summary>
  [JsonPropertyName("type")] public string Type { get; init; } = "POINT";
  /// <summary>Well-Known Text in EPSG:4326.</summary>
  [JsonPropertyName("wkt")] public string Wkt { get; init; } = "";
  /// <summary>Provenance, e.g. point→origin | geom | brep+geom.</summary>
  [JsonPropertyName("source")] public string? Source { get; init; }
}

/// <summary>One element's extracted, pre-mapping data. DImES applies mapping to this.</summary>
public sealed record FeatureRecord
{
  [JsonPropertyName("elementId")] public string ElementId { get; init; } = "";
  [JsonPropertyName("classFullName")] public string ClassFullName { get; init; } = "";
  [JsonPropertyName("userLabel")] public string? UserLabel { get; init; }
  /// <summary>Element-level source property values (raw, keyed by source property name).</summary>
  [JsonPropertyName("properties")] public Dictionary<string, string?> Properties { get; init; } = new();
  /// <summary>Aspect-level source property values (raw, keyed by source property name).</summary>
  [JsonPropertyName("aspectProperties")] public Dictionary<string, string?> AspectProperties { get; init; } = new();
  /// <summary>Processed geometry (already WGS84 WKT), or null when none/unavailable.</summary>
  [JsonPropertyName("geometry")] public FeatureGeometry? Geometry { get; init; }
}

/// <summary>Page bounds for a batch.</summary>
public sealed record StagingPage
{
  [JsonPropertyName("index")] public int Index { get; init; }
  [JsonPropertyName("size")] public int Size { get; init; }
  [JsonPropertyName("isLast")] public bool IsLast { get; init; }
}

/// <summary>A page of features for ONE class, posted to the DImES staging API.</summary>
public sealed record StagingBatch
{
  [JsonPropertyName("jobId")] public string JobId { get; init; } = "";
  [JsonPropertyName("iTwinId")] public string ITwinId { get; init; } = "";
  [JsonPropertyName("iModelId")] public string IModelId { get; init; } = "";
  [JsonPropertyName("changesetId")] public string ChangesetId { get; init; } = "";
  [JsonPropertyName("className")] public string ClassName { get; init; } = "";
  [JsonPropertyName("page")] public StagingPage Page { get; init; } = new();
  [JsonPropertyName("features")] public List<FeatureRecord> Features { get; init; } = new();
}

/// <summary>DImES response to a posted batch.</summary>
public sealed record StagingBatchResult
{
  [JsonPropertyName("received")] public int Received { get; init; }
  [JsonPropertyName("staged")] public int Staged { get; init; }
  [JsonPropertyName("geometriesStaged")] public int GeometriesStaged { get; init; }
  [JsonPropertyName("skipped")] public int Skipped { get; init; }
  [JsonPropertyName("errors")] public List<string> Errors { get; init; } = new();
}

// ─────────────────────────────────────────────────────────────────────────────
// Client-side request / response envelopes for the Job Framework REST surface.
// (The concrete Job Framework API is environment-specific; these are the seam.)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Body posted to create a job: which agent to run + its parameters (the JobSpec).</summary>
public sealed record CreateJobRequest
{
  [JsonPropertyName("agentId")] public string AgentId { get; init; } = "imodel-data-import-agent";
  [JsonPropertyName("iTwinId")] public string ITwinId { get; init; } = "";
  [JsonPropertyName("iModelId")] public string IModelId { get; init; } = "";
  [JsonPropertyName("spec")] public JobSpec Spec { get; init; } = new();
}

/// <summary>Response to job creation.</summary>
public sealed record CreateJobResponse
{
  [JsonPropertyName("jobId")] public string JobId { get; init; } = "";
  [JsonPropertyName("state")] public string State { get; init; } = JobStates.Queued;
  [JsonPropertyName("message")] public string? Message { get; init; }
}

/// <summary>Current status of a job.</summary>
public sealed record JobStatusResponse
{
  [JsonPropertyName("jobId")] public string JobId { get; init; } = "";
  [JsonPropertyName("state")] public string State { get; init; } = JobStates.Queued;
  [JsonPropertyName("processed")] public int Processed { get; init; }
  [JsonPropertyName("total")] public int Total { get; init; }
  [JsonPropertyName("className")] public string? ClassName { get; init; }
  [JsonPropertyName("message")] public string? Message { get; init; }
  [JsonPropertyName("error")] public string? Error { get; init; }
}
