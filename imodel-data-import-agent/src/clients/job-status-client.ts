/*---------------------------------------------------------------------------------------------
 * Job Framework status client.
 *
 * Reports progress and final state back to the Job Framework. When no jobStatusUrl is
 * configured (e.g. local runs) it degrades gracefully to console logging, so the agent is
 * runnable without the framework present.
 *
 * The Job Framework's concrete status contract is environment-specific; this client targets a
 * simple REST shape and is the single seam to adapt if the platform SDK differs:
 *   POST {base}/jobs/{jobId}/progress   { JobProgress }
 *   POST {base}/jobs/{jobId}/complete   { JobProgress }
 *--------------------------------------------------------------------------------------------*/
import type { JobProgress, JobState } from "../agent/contracts";
import { isRetryableHttp, withRetry } from "../agent/retry";

export interface JobStatusOptions {
  jobId: string;
  /** Job Framework status base URL. Omit to log-only (local runs). */
  baseUrl?: string;
  accessToken?: string;
  timeoutMs?: number;
}

export class JobStatusClient {
  private readonly jobId: string;
  private readonly baseUrl?: string;
  private readonly token?: string;
  private readonly timeoutMs: number;

  constructor(opts: JobStatusOptions) {
    this.jobId = opts.jobId;
    this.baseUrl = opts.baseUrl?.replace(/\/+$/, "");
    this.token = opts.accessToken;
    this.timeoutMs = opts.timeoutMs ?? 15_000;
  }

  async progress(
    p: Omit<JobProgress, "jobId" | "state"> & { state?: JobState },
  ): Promise<void> {
    const body: JobProgress = {
      jobId: this.jobId,
      state: p.state ?? "running",
      ...p,
    };
    await this.post("progress", body);
    console.error(
      `[status] ${body.state} ${body.className ?? ""} ${body.processed}/${body.total}` +
        `${body.page !== undefined ? ` (page ${body.page})` : ""}`,
    );
  }

  async complete(
    processed: number,
    total: number,
    error?: string,
  ): Promise<void> {
    const body: JobProgress = {
      jobId: this.jobId,
      state: error ? "failed" : "succeeded",
      processed,
      total,
      error,
    };
    await this.post("complete", body);
    console.error(
      `[status] ${body.state} — ${processed}/${total}${error ? ` — ${error}` : ""}`,
    );
  }

  private async post(
    path: "progress" | "complete",
    body: JobProgress,
  ): Promise<void> {
    if (!this.baseUrl) return; // log-only mode
    const url = `${this.baseUrl}/jobs/${encodeURIComponent(this.jobId)}/${path}`;
    try {
      await withRetry(
        async () => {
          const controller = new AbortController();
          const timer = setTimeout(() => controller.abort(), this.timeoutMs);
          try {
            const res = await fetch(url, {
              method: "POST",
              headers: this.headers(),
              body: JSON.stringify(body),
              signal: controller.signal,
            });
            if (!res.ok) {
              const { HttpError } = await import("../agent/retry");
              throw new HttpError(
                res.status,
                `status ${path} returned ${res.status}`,
              );
            }
          } finally {
            clearTimeout(timer);
          }
        },
        { maxAttempts: 3, isRetryable: isRetryableHttp },
      );
    } catch (err) {
      // Status reporting must never fail the job — log and continue.
      console.error(
        `[status] failed to report '${path}': ${err instanceof Error ? err.message : String(err)}`,
      );
    }
  }

  private headers(): Record<string, string> {
    const h: Record<string, string> = { "Content-Type": "application/json" };
    if (this.token)
      h.Authorization = this.token.startsWith("Bearer")
        ? this.token
        : `Bearer ${this.token}`;
    return h;
  }
}
