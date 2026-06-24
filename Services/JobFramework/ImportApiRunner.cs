using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using iModelImportConsole.Auth;
using iModelImportConsole.Config;
using iModelImportConsole.Services.JobFramework;

namespace iModelImportConsole.Services;

/// <summary>
/// All-in-one HTTP host for the console app (the <c>serve</c> command).
///
/// This is how an import is triggered WITHOUT running the Node agent by hand: a caller hits
/// <c>POST /import</c>, and the console app uses its <see cref="JobFrameworkClient"/> to create a
/// new job (which the Job Framework runs as the registered agent). The agent then posts its
/// batches back to <c>POST /staging/batches</c> on this very host (the temporary DImES stand-in),
/// so the entire round-trip runs from one process.
///
/// Routes:
///   GET  /health                 → liveness
///   POST /import                 → build JobSpec from Core DB + create a Job Framework job
///   GET  /import/{jobId}         → job status (via the Job Framework client)
///   POST /staging/batches        → DImES stand-in: stage a batch to the Staging DB
///
/// Usage:
///   dotnet run -- serve [--url http://localhost:5080/] [--env qa]
///
/// When the real DImES service exists, point JobFramework:DimesStagingUrl at it; the agent will
/// post there instead and you can drop the /staging/batches role of this host.
/// </summary>
public static class ImportApiRunner
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public static async Task<int> RunAsync(string[] args)
  {
    var opt = ParseArgs(args);
    var env = opt.GetValueOrDefault("env", "qa");
    // Default to the wildcard prefix so a Docker container (which sends Host: host.docker.internal)
    // is accepted too. Windows HttpListener matches the request's Host header against the prefix,
    // so a "localhost" prefix 400-rejects any other host. The wildcard needs a one-time URL ACL;
    // we fall back to localhost below if it is missing.
    var url = NormalizeUrl(opt.GetValueOrDefault("url", "http://+:5080/"));
    var port = ExtractPort(url, 5080);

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

    // Job Framework client for status lookups (best-effort auth; local stubs may be open).
    var jf = config.GetSection("JobFramework");
    var jobFrameworkUrl = jf["BaseUrl"] ?? "http://localhost:5090";
    var agentId = jf["AgentId"] ?? "imodel-data-import-agent";
    var envConfig = new EnvironmentConfig();
    config.GetSection($"Environments:{env}").Bind(envConfig);

    TokenManager? tokenManager = null;
    if (!string.IsNullOrEmpty(envConfig.Authority))
    {
      try
      {
        var (rawToken, expiresIn) = await TokenManager.AcquireClientCredentialsTokenAsync(envConfig);
        tokenManager = new TokenManager(envConfig, rawToken, expiresIn);
      }
      catch { /* status endpoint may be unauthenticated in local stubs */ }
    }
    using var jobClient = new JobFrameworkClient(jobFrameworkUrl, tokenManager, agentId);

    using var listener = new HttpListener();
    var boundUrl = url;
    try
    {
      listener.Prefixes.Add(url);
      listener.Start();
    }
    catch (HttpListenerException ex)
    {
      // Wildcard / non-localhost prefixes need a one-time URL ACL (or elevation). If it is
      // missing, fall back to localhost so the app still runs for browser/CLI use - but a
      // Docker container will not be able to reach it until the ACL is added.
      var fallback = $"http://localhost:{port}/";
      listener.Prefixes.Clear();
      try
      {
        listener.Prefixes.Add(fallback);
        listener.Start();
        boundUrl = fallback;
        Console.WriteLine($"[WARN] Could not bind {url}: {ex.Message}");
        Console.WriteLine($"       Fell back to {fallback}  (localhost only - Docker containers cannot reach this).");
        Console.WriteLine("       To allow Docker access, run ONCE in an elevated PowerShell, then restart serve:");
        Console.WriteLine($"         netsh http add urlacl url=http://+:{port}/ user={Environment.UserDomainName}\\{Environment.UserName}");
      }
      catch (HttpListenerException ex2)
      {
        Console.WriteLine($"[ERROR] Could not bind {url} or {fallback}: {ex2.Message}");
        Console.WriteLine("        Pick a free --url, or run elevated.");
        return 1;
      }
    }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    // Friendly base for the example URLs (the wildcard prefix itself isn't clickable).
    var shown = boundUrl.Contains('+') ? $"http://localhost:{port}/" : boundUrl;

    Console.WriteLine();
    Console.WriteLine("  iModel Data Import  console API + DImES stand-in  ");
    Console.WriteLine();
    Console.WriteLine($"  Listening : {boundUrl}  (port {port})");
    Console.WriteLine($"  Health    : GET  {shown}health");
    Console.WriteLine($"  Import    : POST {shown}import            (triggers a Job Framework job)");
    Console.WriteLine($"  Status    : GET  {shown}import/{{jobId}}");
    Console.WriteLine($"  Batches   : POST {shown}staging/batches   (agent \u2192 staging, same as STEP 5)");
    if (boundUrl.Contains('+'))
      Console.WriteLine($"  Docker    : POST http://host.docker.internal:{port}/staging/batches  (container \u2192 host)");
    Console.WriteLine($"  Env       : {env}");
    Console.WriteLine($"  Framework : {jobFrameworkUrl}  (agent '{agentId}')");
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
        await HandleAsync(context, coreDb, jobClient, env);
      }
      catch (Exception ex)
      {
        Console.WriteLine($"[WARN] request failed: {ex.Message}");
        TryWriteError(context, 500, ex.Message);
      }
    }

    listener.Stop();
    Console.WriteLine("[serve] stopped.");
    return 0;
  }

  private static async Task HandleAsync(
      HttpListenerContext ctx, CoreDbService coreDb, JobFrameworkClient jobClient, string defaultEnv)
  {
    var req = ctx.Request;
    var method = req.HttpMethod;
    var path = req.Url?.AbsolutePath.TrimEnd('/') ?? "";

    // GET /health (also answer GET / for convenience).
    if (method == "GET" && (path == "/health" || path == ""))
    {
      await WriteJsonAsync(ctx, 200, new { status = "ok", service = "imodel-data-import-console" });
      return;
    }

    // POST /import — trigger a new import job via the Job Framework client.
    if (method == "POST" && path == "/import")
    {
      await HandleImportAsync(ctx, defaultEnv);
      return;
    }

    // GET /import/{jobId} — job status.
    if (method == "GET" && path.StartsWith("/import/", StringComparison.Ordinal))
    {
      var jobId = Uri.UnescapeDataString(path["/import/".Length..]);
      await HandleStatusAsync(ctx, jobClient, jobId);
      return;
    }

    // POST /staging/batches — DImES stand-in (agent → staging).
    if (method == "POST" && path == "/staging/batches")
    {
      await HandleStagingAsync(ctx, coreDb);
      return;
    }

    await WriteJsonAsync(ctx, 404, new { error = $"No route for {method} {path}" });
  }

  private static async Task HandleImportAsync(HttpListenerContext ctx, string defaultEnv)
  {
    ImportRequest? body;
    try
    {
      var raw = await ReadBodyAsync(ctx.Request);
      body = string.IsNullOrWhiteSpace(raw)
          ? new ImportRequest()
          : JsonSerializer.Deserialize<ImportRequest>(raw, Json);
    }
    catch (Exception ex)
    {
      await WriteJsonAsync(ctx, 400, new { ok = false, error = $"Invalid JSON: {ex.Message}" });
      return;
    }

    var options = new ImportOptions
    {
      Env = string.IsNullOrWhiteSpace(body!.Env) ? defaultEnv : body.Env!,
      ClassFilter = body.Class,
      GeometryMode = body.GeometryMode,
      PageSize = body.PageSize ?? 200,
      ChordTolerance = body.Tol ?? 0.01,
      ITwinId = body.ITwinId,
      IModelId = body.IModelId,
      ChangesetId = body.ChangesetId,
      DryRun = body.DryRun,
    };

    // Trigger via the Job Framework client (same core the CLI uses).
    var result = await ImportJobRunner.CreateImportJobAsync(
        options, log: msg => Console.WriteLine($"[import] {msg}"));

    if (!result.Ok)
    {
      await WriteJsonAsync(ctx, 400, new { ok = false, error = result.Message });
      return;
    }

    if (options.DryRun)
    {
      await WriteJsonAsync(ctx, 200, new
      {
        ok = true,
        dryRun = true,
        classes = result.Classes,
        spec = result.Spec,
      });
      return;
    }

    Console.WriteLine($"[import] job {result.JobId} created (state={result.State}).");
    await WriteJsonAsync(ctx, 202, new
    {
      ok = true,
      jobId = result.JobId,
      state = result.State,
      classes = result.Classes,
      message = result.Message,
      statusUrl = $"/import/{result.JobId}",
    });
  }

  private static async Task HandleStatusAsync(HttpListenerContext ctx, JobFrameworkClient jobClient, string jobId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      await WriteJsonAsync(ctx, 400, new { ok = false, error = "jobId is required." });
      return;
    }

    try
    {
      var status = await jobClient.GetStatusAsync(jobId);
      await WriteJsonAsync(ctx, 200, status);
    }
    catch (JobFrameworkException ex)
    {
      await WriteJsonAsync(ctx, ex.StatusCode is >= 400 and < 600 ? ex.StatusCode : 502,
          new { ok = false, error = ex.Message });
    }
  }

  private static async Task HandleStagingAsync(HttpListenerContext ctx, CoreDbService coreDb)
  {
    StagingBatch? batch;
    try
    {
      var raw = await ReadBodyAsync(ctx.Request);
      batch = JsonSerializer.Deserialize<StagingBatch>(raw, Json);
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

    var (notFound, result) = await DimesStubRunner.StageBatchAsync(batch, coreDb);
    await WriteJsonAsync(ctx, notFound ? 404 : 202, result);
    Console.WriteLine(
        $"[staging] {batch.ClassName} page {batch.Page.Index} " +
        $"received={result.Received} staged={result.Staged} geom={result.GeometriesStaged} " +
        $"skipped={result.Skipped}{(notFound ? "  (no mapping)" : "")}");
  }

  private static async Task<string> ReadBodyAsync(HttpListenerRequest req)
  {
    using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
    return await reader.ReadToEndAsync();
  }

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

  /// <summary>Pull the TCP port out of a prefix like http://+:5080/ or http://localhost:5080/.</summary>
  private static int ExtractPort(string url, int fallback)
  {
    var m = System.Text.RegularExpressions.Regex.Match(url, @":(\d+)/?$");
    return m.Success && int.TryParse(m.Groups[1].Value, out var p) ? p : fallback;
  }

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

  /// <summary>Request body for POST /import (all fields optional; fall back to appsettings).</summary>
  private sealed record ImportRequest
  {
    [JsonPropertyName("env")] public string? Env { get; init; }
    /// <summary>Only mapped classes whose name contains this substring.</summary>
    [JsonPropertyName("class")] public string? Class { get; init; }
    /// <summary>point | 2d-footprint | none.</summary>
    [JsonPropertyName("geometryMode")] public string? GeometryMode { get; init; }
    [JsonPropertyName("pageSize")] public int? PageSize { get; init; }
    [JsonPropertyName("tol")] public double? Tol { get; init; }
    [JsonPropertyName("iTwinId")] public string? ITwinId { get; init; }
    [JsonPropertyName("iModelId")] public string? IModelId { get; init; }
    [JsonPropertyName("changesetId")] public string? ChangesetId { get; init; }
    /// <summary>If true, return the JobSpec without creating a job.</summary>
    [JsonPropertyName("dryRun")] public bool DryRun { get; init; }
  }
}
