using System.Net.Http.Json;
using System.Text.Json;
using iModelImportConsole.Auth;

namespace iModelImportConsole.Services.JobFramework;

/// <summary>
/// Service-side client for the Bentley Job Framework — modelled on the changed-elements
/// <c>JobFrameworkClient.cs</c> reference. Creates jobs on demand and monitors their status.
///
/// The .NET console app is the Job Framework <b>client</b>: it builds a <see cref="JobSpec"/>
/// from the Core DB mapping and asks the framework to run the registered Node agent
/// (<c>imodel-data-import-agent</c>). It never touches the iModel or the Staging DB directly.
///
/// The concrete Job Framework REST surface is environment-specific. This client targets a clean
/// shape and is the single seam to adapt if the platform SDK differs:
/// <list type="bullet">
///   <item>POST   {BaseUrl}/jobs           → create a job        (body: <see cref="CreateJobRequest"/>)</item>
///   <item>GET    {BaseUrl}/jobs/{jobId}    → read job status     (→ <see cref="JobStatusResponse"/>)</item>
///   <item>DELETE {BaseUrl}/jobs/{jobId}    → cancel a job        (optional)</item>
/// </list>
/// </summary>
public sealed class JobFrameworkClient : IDisposable
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
  };

  private readonly HttpClient _http;
  private readonly bool _ownsHttp;
  private readonly TokenManager? _token;
  private readonly string _agentId;

  /// <param name="baseUrl">Job Framework API base URL.</param>
  /// <param name="token">Token source for service-to-service auth (optional for local stubs).</param>
  /// <param name="agentId">Registered agent id to run (see agent-job-registration.yaml).</param>
  /// <param name="timeout">Per-request timeout (default 100s).</param>
  public JobFrameworkClient(
      string baseUrl,
      TokenManager? token = null,
      string agentId = "imodel-data-import-agent",
      TimeSpan? timeout = null)
  {
    _http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = timeout ?? TimeSpan.FromSeconds(100) };
    _ownsHttp = true;
    _token = token;
    _agentId = agentId;
  }

  /// <summary>Test seam — inject a pre-configured HttpClient (BaseAddress set).</summary>
  public JobFrameworkClient(HttpClient http, TokenManager? token = null, string agentId = "imodel-data-import-agent")
  {
    _http = http;
    _ownsHttp = false;
    _token = token;
    _agentId = agentId;
  }

  /// <summary>Create a job from a <see cref="JobSpec"/>. Returns the framework-assigned job id.</summary>
  public async Task<CreateJobResponse> CreateJobAsync(JobSpec spec, CancellationToken ct = default)
  {
    var req = new CreateJobRequest
    {
      AgentId = _agentId,
      ITwinId = spec.ITwinId,
      IModelId = spec.IModelId,
      Spec = spec,
    };

    using var msg = new HttpRequestMessage(HttpMethod.Post, "/jobs")
    {
      Content = JsonContent.Create(req, options: Json),
    };
    await AuthorizeAsync(msg, ct);

    using var resp = await _http.SendAsync(msg, ct);
    var body = await resp.Content.ReadAsStringAsync(ct);
    if (!resp.IsSuccessStatusCode)
      throw new JobFrameworkException((int)resp.StatusCode, $"CreateJob failed: {resp.StatusCode} {body}");

    return Deserialize<CreateJobResponse>(body)
           ?? throw new JobFrameworkException(0, "CreateJob returned an empty/invalid body.");
  }

  /// <summary>Read the current status of a job.</summary>
  public async Task<JobStatusResponse> GetStatusAsync(string jobId, CancellationToken ct = default)
  {
    using var msg = new HttpRequestMessage(HttpMethod.Get, $"/jobs/{Uri.EscapeDataString(jobId)}");
    await AuthorizeAsync(msg, ct);

    using var resp = await _http.SendAsync(msg, ct);
    var body = await resp.Content.ReadAsStringAsync(ct);
    if (!resp.IsSuccessStatusCode)
      throw new JobFrameworkException((int)resp.StatusCode, $"GetStatus failed: {resp.StatusCode} {body}");

    return Deserialize<JobStatusResponse>(body)
           ?? throw new JobFrameworkException(0, "GetStatus returned an empty/invalid body.");
  }

  /// <summary>Request cancellation of a job (best effort).</summary>
  public async Task CancelAsync(string jobId, CancellationToken ct = default)
  {
    using var msg = new HttpRequestMessage(HttpMethod.Delete, $"/jobs/{Uri.EscapeDataString(jobId)}");
    await AuthorizeAsync(msg, ct);
    using var resp = await _http.SendAsync(msg, ct);
    // Swallow non-success on cancel — it is advisory.
  }

  /// <summary>
  /// Poll job status until it reaches a terminal state (succeeded/failed), the timeout elapses,
  /// or cancellation is requested. Invokes <paramref name="onUpdate"/> on each status change.
  /// </summary>
  public async Task<JobStatusResponse> WaitForCompletionAsync(
      string jobId,
      TimeSpan? pollInterval = null,
      TimeSpan? timeout = null,
      Action<JobStatusResponse>? onUpdate = null,
      CancellationToken ct = default)
  {
    var interval = pollInterval ?? TimeSpan.FromSeconds(5);
    var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromHours(2));

    string? lastSignature = null;
    while (true)
    {
      ct.ThrowIfCancellationRequested();
      var status = await GetStatusAsync(jobId, ct);

      var signature = $"{status.State}:{status.Processed}/{status.Total}:{status.ClassName}";
      if (signature != lastSignature)
      {
        onUpdate?.Invoke(status);
        lastSignature = signature;
      }

      if (JobStates.IsTerminal(status.State))
        return status;

      if (DateTimeOffset.UtcNow > deadline)
        throw new JobFrameworkException(0, $"Timed out waiting for job {jobId} (last state: {status.State}).");

      await Task.Delay(interval, ct);
    }
  }

  private async Task AuthorizeAsync(HttpRequestMessage msg, CancellationToken ct)
  {
    if (_token is null) return;
    var raw = await _token.GetValidTokenAsync(ct);
    msg.Headers.TryAddWithoutValidation(
        "Authorization", raw.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase) ? raw : $"Bearer {raw}");
  }

  private static T? Deserialize<T>(string body) =>
      string.IsNullOrWhiteSpace(body) ? default : JsonSerializer.Deserialize<T>(body, Json);

  public void Dispose()
  {
    if (_ownsHttp) _http.Dispose();
  }
}

/// <summary>Raised on a non-success Job Framework response.</summary>
public sealed class JobFrameworkException : Exception
{
  public int StatusCode { get; }
  public JobFrameworkException(int statusCode, string message) : base(message) => StatusCode = statusCode;
}
