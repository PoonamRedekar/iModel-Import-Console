/*---------------------------------------------------------------------------------------------
 * DImES Staging API client.
 *
 * The ONLY way processed iModel data leaves the agent. The agent has NO database access; it
 * POSTs feature batches to DImES, which loads mapping config from Core DB, applies it, and
 * writes to the Staging DB. Calls are retried with exponential backoff on transient failures.
 *--------------------------------------------------------------------------------------------*/
import type { StagingBatch, StagingBatchResult } from "../agent/contracts";
import { HttpError, isRetryableHttp, withRetry } from "../agent/retry";

export interface DimesClientOptions {
  /** DImES base URL, e.g. https://qa-dimes.bentley.com. */
  baseUrl: string;
  /** Optional bearer token for service-to-service auth. */
  accessToken?: string;
  /** Per-request timeout in ms (default 60s). */
  timeoutMs?: number;
  /** Total attempts per call (default 4). */
  maxAttempts?: number;
}

export class DimesStagingClient {
  private readonly baseUrl: string;
  private readonly token?: string;
  private readonly timeoutMs: number;
  private readonly maxAttempts: number;

  constructor(opts: DimesClientOptions) {
    this.baseUrl = opts.baseUrl.replace(/\/+$/, "");
    this.token = opts.accessToken;
    this.timeoutMs = opts.timeoutMs ?? 60_000;
    this.maxAttempts = opts.maxAttempts ?? 4;
  }

  /** POST one batch of features for a class/page. Retries transient failures. */
  async postBatch(batch: StagingBatch): Promise<StagingBatchResult> {
    return withRetry(() => this.send(batch), {
      maxAttempts: this.maxAttempts,
      isRetryable: isRetryableHttp,
      onRetry: (attempt, delay, err) =>
        console.error(
          `[dimes] batch retry ${attempt}/${this.maxAttempts} in ${delay}ms ` +
            `(class=${batch.className} page=${batch.page.index}): ${errMsg(err)}`,
        ),
    });
  }

  /** Liveness probe against the DImES staging API. */
  async health(): Promise<boolean> {
    try {
      const res = await this.fetchWithTimeout(`${this.baseUrl}/health`, {
        method: "GET",
      });
      return res.ok;
    } catch {
      return false;
    }
  }

  private async send(batch: StagingBatch): Promise<StagingBatchResult> {
    const res = await this.fetchWithTimeout(`${this.baseUrl}/staging/batches`, {
      method: "POST",
      headers: this.headers(),
      body: JSON.stringify(batch),
    });
    const text = await res.text();
    if (!res.ok) {
      throw new HttpError(
        res.status,
        `DImES staging returned ${res.status}`,
        text,
      );
    }
    return (text ? JSON.parse(text) : {}) as StagingBatchResult;
  }

  private headers(): Record<string, string> {
    const h: Record<string, string> = { "Content-Type": "application/json" };
    if (this.token)
      h.Authorization = this.token.startsWith("Bearer")
        ? this.token
        : `Bearer ${this.token}`;
    return h;
  }

  private async fetchWithTimeout(
    url: string,
    init: RequestInit,
  ): Promise<Response> {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), this.timeoutMs);
    try {
      return await fetch(url, { ...init, signal: controller.signal });
    } finally {
      clearTimeout(timer);
    }
  }
}

function errMsg(err: unknown): string {
  if (err instanceof HttpError)
    return `${err.message}${err.body ? ` — ${err.body.slice(0, 200)}` : ""}`;
  return err instanceof Error ? err.message : String(err);
}
