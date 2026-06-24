using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using iModelImportConsole.Auth;
using iModelImportConsole.Config;
using iModelImportConsole.Services.JobFramework;

namespace iModelImportConsole.Services;

/// <summary>
/// IMPORT-JOB path (invoked with <c>import-job</c> as the first CLI arg).
///
/// This is the Job Framework <b>client</b> entrypoint. It does the ONE thing the client is
/// responsible for: read the Core DB mapping, build a <see cref="JobSpec"/>, and ask the Job
/// Framework to run the Node agent (<c>imodel-data-import-agent</c>) — which performs all
/// iModel retrieval and pushes processed batches to the DImES staging API.
///
/// The client touches only the Core DB (to learn WHAT is mapped). It never opens the iModel and
/// never writes to the Staging DB — those concerns belong to the agent and DImES respectively.
///
/// Usage:
///   dotnet run -- import-job --dry-run                       # print the JobSpec, create nothing
///   dotnet run -- import-job --class Deck                    # only mapped classes containing "Deck"
///   dotnet run -- import-job --geometry-mode 2d-footprint    # opt into footprint geometry
///   dotnet run -- import-job --watch                         # create + poll until completion
///   dotnet run -- import-job --job-framework-url https://qa-jobs.bentley.com --dimes-url https://qa-dimes.bentley.com
/// </summary>
public static class ImportJobRunner
{
  private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
  private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

  // ── CLI entrypoint (import-job) ───────────────────────────────────────────
  // Thin wrapper: parse args → ImportOptions → shared core → print + watch.
  public static async Task<int> RunAsync(string[] args)
  {
    var opt = ParseArgs(args);
    bool watch = opt.ContainsKey("watch");
    var options = OptionsFromArgs(opt);

    var result = await CreateImportJobAsync(options, Console.WriteLine);
    if (!result.Ok)
    {
      if (!string.IsNullOrEmpty(result.Message))
        Console.WriteLine($"[ERROR] {result.Message}");
      return 1;
    }

    if (options.DryRun)
      return 0; // CreateImportJobAsync already logged the JobSpec.

    Console.WriteLine($"[OK] Job created: {result.JobId}  state={result.State}");

    if (watch && !string.IsNullOrEmpty(result.JobId))
      return await StatusAsync(new[] { "--env", options.Env, "--job", result.JobId!, "--watch" });

    Console.WriteLine("     Monitor with:  dotnet run -- import-job-status --job " + result.JobId);
    return 0;
  }

  /// <summary>
  /// Build a <see cref="JobSpec"/> from the Core DB mapping and (unless
  /// <see cref="ImportOptions.DryRun"/>) create the job via the Job Framework client.
  /// Shared by the CLI (<c>import-job</c>) and the HTTP API (<c>POST /import</c>) so both paths
  /// trigger imports identically. The outcome is returned, never thrown;
  /// <paramref name="log"/> receives human-readable progress (Console for the CLI, null for the API).
  /// </summary>
  public static async Task<ImportJobResult> CreateImportJobAsync(
      ImportOptions options, Action<string>? log = null, CancellationToken ct = default)
  {
    var env = string.IsNullOrWhiteSpace(options.Env) ? "qa" : options.Env;
    var geometryMode = NormalizeGeometryMode(options.GeometryMode);
    var pageSize = options.PageSize > 0 ? options.PageSize : 200;
    var chordTol = options.ChordTolerance > 0 ? options.ChordTolerance : 0.01;

    // ── Load config (same pattern as the other runners) ──────────────────
    var config = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: false)
        .AddJsonFile("appsettings.Development.json", optional: true)
        .Build();

    var envConfig = new EnvironmentConfig();
    config.GetSection($"Environments:{env}").Bind(envConfig);
    if (string.IsNullOrEmpty(envConfig.Authority))
      return ImportJobResult.Fail($"Environment '{env}' not found in appsettings.json");

    var defaults = config.GetSection("Defaults");
    var iTwinId = Coalesce(options.ITwinId, defaults["ITwinId"]);
    var iModelId = Coalesce(options.IModelId, defaults["IModelId"]);
    var changesetId = Coalesce(options.ChangesetId, defaults["ChangesetId"]) ?? "";
    if (string.IsNullOrEmpty(iTwinId) || string.IsNullOrEmpty(iModelId))
      return ImportJobResult.Fail("iTwinId / iModelId missing (set Defaults in appsettings or pass itwin/imodel).");

    // Service endpoints (request → appsettings:JobFramework → sensible local defaults).
    var jf = config.GetSection("JobFramework");
    var jobFrameworkUrl = Coalesce(options.JobFrameworkUrl, jf["BaseUrl"]) ?? "http://localhost:5090";
    var dimesUrl = Coalesce(options.DimesUrl, jf["DimesStagingUrl"]) ?? "http://localhost:5080";
    var statusUrl = Coalesce(options.StatusUrl, jf["JobStatusUrl"]);
    var agentId = jf["AgentId"] ?? "imodel-data-import-agent";

    var dbConfig = new DatabaseConfig();
    config.GetSection("Database").Bind(dbConfig);

    if (!Guid.TryParse(iTwinId, out var iTwinGuid))
      return ImportJobResult.Fail($"iTwinId '{iTwinId}' is not a valid GUID.");

    log?.Invoke("");
    log?.Invoke("   IMPORT JOB  build JobSpec from Core DB → create Job Framework job   ");
    log?.Invoke("");
    log?.Invoke($"  Env            : {env}");
    log?.Invoke($"  iTwinId        : {iTwinId}");
    log?.Invoke($"  iModelId       : {iModelId}");
    log?.Invoke($"  Changeset      : {(string.IsNullOrEmpty(changesetId) ? "(latest)" : changesetId)}");
    log?.Invoke($"  Geometry mode  : {geometryMode}");
    log?.Invoke($"  Page size      : {pageSize}");
    log?.Invoke($"  DImES URL      : {dimesUrl}");
    log?.Invoke($"  Job Framework  : {jobFrameworkUrl}  (agent '{agentId}')");
    log?.Invoke("");

    // ── Build ClassSpecs from the Core DB mapping (client's ONLY data access) ──
    var coreDb = new CoreDbService(dbConfig);
    List<DataSegmentInfo> segments;
    try
    {
      segments = await coreDb.GetAllDataSegmentsAsync(iTwinGuid);
    }
    catch (Exception ex)
    {
      return ImportJobResult.Fail($"Could not read Core DB segments: {ex.Message}");
    }

    var classes = new List<ClassSpec>();
    foreach (var segment in segments)
    {
      var className = TryReadClassName(segment.Metadata);
      if (string.IsNullOrEmpty(className)) continue;
      if (!string.IsNullOrEmpty(options.ClassFilter) &&
          !className.Contains(options.ClassFilter, StringComparison.OrdinalIgnoreCase))
        continue;

      var props = await coreDb.GetSegmentPropertiesAsync(iTwinGuid, segment.Id);
      // Flat mapped source names; the agent splits element vs aspect via iModel metadata.
      var propNames = props
          .Where(p => !p.IsGeometry)
          .OrderBy(p => p.Sequence)
          .Select(p => p.Name)
          .Where(n => !string.IsNullOrWhiteSpace(n))
          .Distinct(StringComparer.OrdinalIgnoreCase)
          .ToList();

      classes.Add(new ClassSpec { ClassName = className!, Properties = propNames });
    }

    if (classes.Count == 0)
      return ImportJobResult.Fail("No mapped ECClasses matched — nothing to import.");

    var jobId = $"imp-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString()[..8]}";
    var spec = new JobSpec
    {
      JobId = jobId,
      ITwinId = iTwinId,
      IModelId = iModelId,
      ChangesetId = changesetId,
      Environment = env,
      GeometryMode = geometryMode,
      PageSize = pageSize,
      ChordTolerance = chordTol,
      DimesStagingUrl = dimesUrl,
      JobStatusUrl = statusUrl,
      Classes = classes,
    };

    log?.Invoke($"[INFO] JobSpec built: {classes.Count} class(es), " +
                $"{classes.Sum(c => c.Properties.Count)} mapped property name(s).");
    foreach (var c in classes)
      log?.Invoke($"   • {c.ClassName}  ({c.Properties.Count} prop(s))");
    log?.Invoke("");

    if (options.DryRun)
    {
      log?.Invoke("[DRY-RUN] JobSpec (no job created):");
      log?.Invoke(JsonSerializer.Serialize(spec, Pretty));
      return new ImportJobResult
      {
        Ok = true,
        State = "dry-run",
        Spec = spec,
        Classes = classes.Select(c => c.ClassName).ToList(),
      };
    }

    // ── Authenticate + create the job via the Job Framework ──────────────
    TokenManager tokenManager;
    try
    {
      var (rawToken, expiresIn) = await TokenManager.AcquireClientCredentialsTokenAsync(envConfig, ct);
      tokenManager = new TokenManager(envConfig, rawToken, expiresIn);
    }
    catch (Exception ex)
    {
      return ImportJobResult.Fail($"Authentication failed: {ex.Message}");
    }

    using var client = new JobFrameworkClient(jobFrameworkUrl, tokenManager, agentId);

    try
    {
      var created = await client.CreateJobAsync(spec, ct);
      return new ImportJobResult
      {
        Ok = true,
        JobId = created.JobId,
        State = created.State,
        Message = created.Message,
        Classes = classes.Select(c => c.ClassName).ToList(),
      };
    }
    catch (JobFrameworkException ex)
    {
      return ImportJobResult.Fail($"Job creation failed (HTTP {ex.StatusCode}): {ex.Message}");
    }
  }

  /// <summary>Poll/print the current status of a job by id.</summary>
  public static async Task<int> StatusAsync(string[] args)
  {
    var opt = ParseArgs(args);
    var env = opt.GetValueOrDefault("env", "qa");
    var jobId = opt.GetValueOrDefault("job");
    bool watch = opt.ContainsKey("watch");
    var ct = CancellationToken.None;

    if (string.IsNullOrEmpty(jobId))
    {
      Console.WriteLine("[ERROR] --job <jobId> is required.");
      return 1;
    }

    var config = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: false)
        .AddJsonFile("appsettings.Development.json", optional: true)
        .Build();

    var envConfig = new EnvironmentConfig();
    config.GetSection($"Environments:{env}").Bind(envConfig);

    var jf = config.GetSection("JobFramework");
    var jobFrameworkUrl = opt.GetValueOrDefault("job-framework-url", jf["BaseUrl"] ?? "http://localhost:5090");
    var agentId = jf["AgentId"] ?? "imodel-data-import-agent";

    TokenManager? tokenManager = null;
    if (!string.IsNullOrEmpty(envConfig.Authority))
    {
      try
      {
        var (rawToken, expiresIn) = await TokenManager.AcquireClientCredentialsTokenAsync(envConfig, ct);
        tokenManager = new TokenManager(envConfig, rawToken, expiresIn);
      }
      catch { /* status endpoint may be unauthenticated in local stubs */ }
    }

    using var client = new JobFrameworkClient(jobFrameworkUrl, tokenManager, agentId);

    try
    {
      if (watch)
      {
        var final = await client.WaitForCompletionAsync(
            jobId,
            onUpdate: s => Console.WriteLine($"   [{s.State,-9}] {s.ClassName,-28} {s.Processed}/{s.Total}"),
            ct: ct);
        Console.WriteLine($"[DONE] {final.JobId} → {final.State} ({final.Processed}/{final.Total})");
        return string.Equals(final.State, JobStates.Succeeded, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
      }

      var status = await client.GetStatusAsync(jobId, ct);
      Console.WriteLine($"Job {status.JobId}: {status.State}  {status.Processed}/{status.Total}" +
                        (string.IsNullOrEmpty(status.ClassName) ? "" : $"  ({status.ClassName})") +
                        (string.IsNullOrEmpty(status.Error) ? "" : $"\n  error: {status.Error}"));
      return 0;
    }
    catch (JobFrameworkException ex)
    {
      Console.WriteLine($"[ERROR] {ex.Message}");
      return 1;
    }
  }

  private static string? TryReadClassName(string? metadata)
  {
    if (string.IsNullOrEmpty(metadata)) return null;
    try
    {
      using var doc = JsonDocument.Parse(metadata);
      return doc.RootElement.TryGetProperty("className", out var cn) ? cn.GetString() : null;
    }
    catch { return null; }
  }

  private static string NormalizeGeometryMode(string? raw)
  {
    var v = (raw ?? "").Trim().ToLowerInvariant();
    return v is "2d-footprint" or "2dfootprint" or "footprint" or "2d" ? GeometryModes.Footprint
         : v is "none" or "off" ? GeometryModes.None
         : GeometryModes.Point;
  }

  /// <summary>First non-blank value, else null.</summary>
  private static string? Coalesce(string? a, string? b) =>
      !string.IsNullOrWhiteSpace(a) ? a : (!string.IsNullOrWhiteSpace(b) ? b : null);

  /// <summary>Map the CLI "--key value" dictionary to the shared <see cref="ImportOptions"/>.</summary>
  private static ImportOptions OptionsFromArgs(Dictionary<string, string> opt) => new()
  {
    Env = opt.GetValueOrDefault("env", "qa"),
    ClassFilter = opt.GetValueOrDefault("class"),
    GeometryMode = opt.GetValueOrDefault("geometry-mode"),
    PageSize = int.TryParse(opt.GetValueOrDefault("page-size", "200"), NumberStyles.Integer, Inv, out var ps) ? ps : 200,
    ChordTolerance = double.TryParse(opt.GetValueOrDefault("tol", "0.01"), NumberStyles.Float, Inv, out var ct0) ? ct0 : 0.01,
    ITwinId = opt.GetValueOrDefault("itwin"),
    IModelId = opt.GetValueOrDefault("imodel"),
    ChangesetId = opt.GetValueOrDefault("changeset"),
    DryRun = opt.ContainsKey("dry-run"),
    JobFrameworkUrl = opt.GetValueOrDefault("job-framework-url"),
    DimesUrl = opt.GetValueOrDefault("dimes-url"),
    StatusUrl = opt.GetValueOrDefault("status-url"),
  };

  /// <summary>Minimal "--key value" / "--flag" parser (same style as the other runners).</summary>
  private static Dictionary<string, string> ParseArgs(string[] args)
  {
    var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (int i = 0; i < args.Length; i++)
    {
      if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
      var key = args[i][2..];
      if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
      {
        opt[key] = args[i + 1];
        i++;
      }
      else
      {
        opt[key] = "true";
      }
    }
    return opt;
  }
}

/// <summary>
/// Inputs for an import run. Shared by the CLI (<c>import-job</c>) and the HTTP API
/// (<c>POST /import</c>). Nullable id/endpoint fields fall back to appsettings inside
/// <see cref="ImportJobRunner.CreateImportJobAsync"/>.
/// </summary>
public sealed record ImportOptions
{
  public string Env { get; init; } = "qa";
  /// <summary>Only mapped classes whose name contains this substring. Null = all.</summary>
  public string? ClassFilter { get; init; }
  /// <summary>Raw geometry mode; normalized by the runner (point | 2d-footprint | none).</summary>
  public string? GeometryMode { get; init; }
  public int PageSize { get; init; } = 200;
  public double ChordTolerance { get; init; } = 0.01;
  public string? ITwinId { get; init; }
  public string? IModelId { get; init; }
  public string? ChangesetId { get; init; }
  public bool DryRun { get; init; }
  public string? JobFrameworkUrl { get; init; }
  public string? DimesUrl { get; init; }
  public string? StatusUrl { get; init; }
}

/// <summary>Structured outcome of <see cref="ImportJobRunner.CreateImportJobAsync"/>.</summary>
public sealed record ImportJobResult
{
  public bool Ok { get; init; }
  public string? JobId { get; init; }
  public string? State { get; init; }
  public string? Message { get; init; }
  /// <summary>Populated on a dry run (the JobSpec that would have been submitted).</summary>
  public JobSpec? Spec { get; init; }
  public List<string> Classes { get; init; } = new();

  public static ImportJobResult Fail(string message) => new() { Ok = false, Message = message };
}
