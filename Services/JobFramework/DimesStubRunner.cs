using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using iModelImportConsole.Config;
using iModelImportConsole.Services.JobFramework;

namespace iModelImportConsole.Services;

/// <summary>
/// TEMPORARY DImES stand-in hosted inside this console app.
///
/// Until the real DImES Staging API is available, the Node agent posts its batches here. This
/// endpoint mirrors the DImES contract (<c>GET /health</c>, <c>POST /staging/batches</c>) and
/// reuses the existing Core DB mapping + Staging DB writers — the very same logic as
/// <c>Program.cs</c> STEP 5 — to actually stage the received data.
///
/// When the real DImES service is ready, point <c>JobFramework:DimesStagingUrl</c> at it and
/// stop running this command; nothing else changes (the agent already targets that URL).
///
/// Usage:
///   dotnet run -- dimes-stub [--url http://localhost:5080/] [--env qa]
/// </summary>
public static class DimesStubRunner
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
  };

  public static async Task<int> RunAsync(string[] args)
  {
    var opt = ParseArgs(args);
    var env = opt.GetValueOrDefault("env", "qa");
    var url = NormalizeUrl(opt.GetValueOrDefault("url", "http://localhost:5080/"));

    var config = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: false)
        .AddJsonFile("appsettings.Development.json", optional: true)
        .Build();

    var dbConfig = new DatabaseConfig();
    config.GetSection("Database").Bind(dbConfig);
    if (string.IsNullOrWhiteSpace(dbConfig.CoreDb) || string.IsNullOrWhiteSpace(dbConfig.StagingDb))
    {
      Console.WriteLine("[ERROR] Database:CoreDb / Database:StagingDb are not configured in appsettings.");
      return 1;
    }

    var coreDb = new CoreDbService(dbConfig);

    using var listener = new HttpListener();
    listener.Prefixes.Add(url);
    try
    {
      listener.Start();
    }
    catch (HttpListenerException ex)
    {
      Console.WriteLine($"[ERROR] Could not bind {url}: {ex.Message}");
      Console.WriteLine("        Pick a free --url, or run elevated for non-localhost prefixes.");
      return 1;
    }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    Console.WriteLine();
    Console.WriteLine("  DImES stand-in (temporary)  receiving agent batches  ");
    Console.WriteLine();
    Console.WriteLine($"  Listening : {url}");
    Console.WriteLine($"  Health    : GET  {url}health");
    Console.WriteLine($"  Batches   : POST {url}staging/batches");
    Console.WriteLine($"  Env       : {env}");
    Console.WriteLine("  Staging   : Core DB mapping + Staging DB writes (same as STEP 5)");
    Console.WriteLine("  Press Ctrl+C to stop.");
    Console.WriteLine();

    while (!cts.IsCancellationRequested)
    {
      HttpListenerContext context;
      try
      {
        context = await listener.GetContextAsync();
      }
      catch when (cts.IsCancellationRequested) { break; }
      catch (Exception ex) { Console.WriteLine($"[WARN] accept failed: {ex.Message}"); continue; }

      try
      {
        await HandleAsync(context, coreDb);
      }
      catch (Exception ex)
      {
        Console.WriteLine($"[WARN] request failed: {ex.Message}");
        TryWriteError(context, 500, ex.Message);
      }
    }

    listener.Stop();
    Console.WriteLine("[dimes-stub] stopped.");
    return 0;
  }

  private static async Task HandleAsync(HttpListenerContext ctx, CoreDbService coreDb)
  {
    var req = ctx.Request;
    var path = req.Url?.AbsolutePath.TrimEnd('/') ?? "";

    // GET /health (also answer GET / for convenience).
    if (req.HttpMethod == "GET" && (path == "/health" || path == ""))
    {
      await WriteJsonAsync(ctx, 200, new { status = "ok" });
      return;
    }

    // POST /staging/batches
    if (req.HttpMethod == "POST" && path == "/staging/batches")
    {
      string rawBody;
      using (var reader = new StreamReader(req.InputStream, req.ContentEncoding))
        rawBody = await reader.ReadToEndAsync();

      StagingBatch? batch;
      try
      {
        batch = JsonSerializer.Deserialize<StagingBatch>(rawBody, Json);
      }
      catch (Exception ex)
      {
        await WriteJsonAsync(ctx, 400, new { error = $"Invalid JSON: {ex.Message}" });
        return;
      }

      if (batch is null || string.IsNullOrEmpty(batch.ITwinId) || string.IsNullOrEmpty(batch.ClassName))
      {
        await WriteJsonAsync(ctx, 400, new { error = "iTwinId and className are required." });
        return;
      }

      var (notFound, result) = await StageBatchAsync(batch, coreDb);
      await WriteJsonAsync(ctx, notFound ? 404 : 202, result);
      Console.WriteLine(
          $"[dimes-stub] {batch.ClassName} page {batch.Page.Index} " +
          $"received={result.Received} staged={result.Staged} geom={result.GeometriesStaged} " +
          $"skipped={result.Skipped}{(notFound ? "  (no mapping)" : "")}");
      return;
    }

    await WriteJsonAsync(ctx, 404, new { error = $"No route for {req.HttpMethod} {path}" });
  }

  /// <summary>
  /// Stage one batch using the SAME Core DB mapping + Staging DB writers as Program.cs STEP 5.
  /// Returns notFound=true (→ HTTP 404) when there is no mapping configuration for the class.
  /// Shared by the standalone <c>dimes-stub</c> command and the all-in-one <c>serve</c> host.
  /// </summary>
  internal static async Task<(bool NotFound, StagingBatchResult Result)> StageBatchAsync(
      StagingBatch batch, CoreDbService coreDb)
  {
    var iTwinGuid = Guid.Parse(batch.ITwinId);

    var segment = await coreDb.FindDataSegmentByClassNameAsync(iTwinGuid, batch.ClassName);
    if (segment is null)
    {
      return (true, new StagingBatchResult
      {
        Received = batch.Features.Count,
        Errors = new() { $"No mapping configuration for class '{batch.ClassName}'." },
      });
    }

    var submission = await coreDb.GetFeatureTypeSubmissionAsync(iTwinGuid, segment.FeatureTypeId);
    if (submission is null)
    {
      return (true, new StagingBatchResult
      {
        Received = batch.Features.Count,
        Errors = new() { $"No feature-type submission for class '{batch.ClassName}'." },
      });
    }

    var mappings = await coreDb.GetPropertyMappingsAsync(iTwinGuid, segment.Id);
    var segProps = await coreDb.GetSegmentPropertiesAsync(iTwinGuid, segment.Id);
    // sourceProperty.Id → sourceProperty.Name (first wins on the off-chance of duplicates).
    var propLookup = segProps
        .GroupBy(p => p.Id)
        .ToDictionary(g => g.Key, g => g.First().Name);

    // Resolve every feature's mapped property values up front, then stage the WHOLE batch in
    // one connection + transaction (CoreDbService.StageFeatureBatchAsync). Per-feature single-row
    // inserts on fresh connections cost ~200ms each over remote Postgres — a 12-feature page took
    // ~2 minutes and blew past the agent's HTTP timeout.
    var writes = new List<StagedFeatureWrite>(batch.Features.Count);
    foreach (var f in batch.Features)
    {
      var props = new List<StagedPropertyWrite>(mappings.Count);
      foreach (var mapping in mappings)
      {
        var srcName = propLookup.GetValueOrDefault(mapping.DataSegmentPropertyId, "");
        string? srcVal = null;
        if (!string.IsNullOrEmpty(srcName))
        {
          if (!f.Properties.TryGetValue(srcName, out srcVal) || srcVal == null)
            f.AspectProperties.TryGetValue(srcName, out srcVal);
        }

        var finalVal = srcVal;
        if (string.IsNullOrEmpty(finalVal) && !string.IsNullOrEmpty(mapping.DefaultValue))
          finalVal = mapping.DefaultValue;
        if (string.IsNullOrEmpty(finalVal) && mapping.UseCurrentDate)
          finalVal = DateTime.UtcNow.ToString("O");

        props.Add(new StagedPropertyWrite(mapping.TargetPropertyId, srcVal, finalVal));
      }

      // Geometry is already geolocated WGS84 WKT from the agent.
      string? geomType = null, geomWkt = null;
      if (f.Geometry is not null && !string.IsNullOrEmpty(f.Geometry.Wkt))
      {
        geomType = MapGeometryType(f.Geometry.Type);
        geomWkt = f.Geometry.Wkt;
      }

      writes.Add(new StagedFeatureWrite(props, geomType, geomWkt));
    }

    int staged = 0, geom = 0;
    var errors = new List<string>();
    try
    {
      (staged, geom) = await coreDb.StageFeatureBatchAsync(
          iTwinGuid, submission.Id, submission.BucketId, writes);
    }
    catch (Exception ex)
    {
      errors.Add(ex.Message);
    }

    return (false, new StagingBatchResult
    {
      Received = batch.Features.Count,
      Staged = staged,
      GeometriesStaged = geom,
      Skipped = batch.Features.Count - staged,
      Errors = errors,
    });
  }

  /// <summary>
  /// The staging geometry_type check constraint allows POINT | LINE | POLYGON. A MULTILINE WKT
  /// (MULTILINESTRING) is stored as-is but labelled LINE so it satisfies the constraint.
  /// </summary>
  private static string MapGeometryType(string? type) => (type ?? "").ToUpperInvariant() switch
  {
    "POLYGON" => "POLYGON",
    "LINE" or "MULTILINE" => "LINE",
    _ => "POINT",
  };

  private static async Task WriteJsonAsync(HttpListenerContext ctx, int statusCode, object body)
  {
    var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
    ctx.Response.StatusCode = statusCode;
    ctx.Response.ContentType = "application/json";
    ctx.Response.ContentLength64 = bytes.Length;
    await ctx.Response.OutputStream.WriteAsync(bytes);
    ctx.Response.Close();
  }

  private static void TryWriteError(HttpListenerContext ctx, int statusCode, string message)
  {
    try
    {
      var bytes = JsonSerializer.SerializeToUtf8Bytes(new { error = message }, Json);
      ctx.Response.StatusCode = statusCode;
      ctx.Response.ContentType = "application/json";
      ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
      ctx.Response.Close();
    }
    catch { /* response may already be closed */ }
  }

  private static string NormalizeUrl(string url) => url.EndsWith("/") ? url : url + "/";

  /// <summary>Minimal "--key value" / "--flag" parser (same style as the other runners).</summary>
  private static Dictionary<string, string> ParseArgs(string[] args)
  {
    var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (int i = 0; i < args.Length; i++)
    {
      if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
      var key = args[i][2..];
      if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
        opt[key] = args[++i];
      else
        opt[key] = "true";
    }
    return opt;
  }
}
