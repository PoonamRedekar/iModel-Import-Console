/*---------------------------------------------------------------------------------------------
 * Retry helper — exponential backoff with jitter.
 *
 * Used for transient failures when posting batches to DImES or reporting status: network
 * blips, 429/503, brief checkpoint hiccups. CPU-bound geometry extraction is NOT retried here
 * (a faceting failure is deterministic); only I/O calls wrap themselves in withRetry().
 *--------------------------------------------------------------------------------------------*/

export interface RetryOptions {
  /** Total attempts including the first (default 4). */
  maxAttempts?: number;
  /** Base delay in ms for attempt 1 (default 500). */
  baseDelayMs?: number;
  /** Cap on any single delay in ms (default 10_000). */
  maxDelayMs?: number;
  /** Return true if the error is worth retrying (default: retry everything). */
  isRetryable?: (err: unknown) => boolean;
  /** Called before each backoff sleep, for logging. */
  onRetry?: (attempt: number, delayMs: number, err: unknown) => void;
}

const sleep = (ms: number): Promise<void> =>
  new Promise((r) => setTimeout(r, ms));

/** Run `fn`, retrying on failure with exponential backoff + jitter. */
export async function withRetry<T>(
  fn: () => Promise<T>,
  opts: RetryOptions = {},
): Promise<T> {
  const maxAttempts = opts.maxAttempts ?? 4;
  const baseDelayMs = opts.baseDelayMs ?? 500;
  const maxDelayMs = opts.maxDelayMs ?? 10_000;
  const isRetryable = opts.isRetryable ?? (() => true);

  let lastErr: unknown;
  for (let attempt = 1; attempt <= maxAttempts; attempt++) {
    try {
      return await fn();
    } catch (err) {
      lastErr = err;
      if (attempt >= maxAttempts || !isRetryable(err)) break;

      // Exponential backoff: base * 2^(attempt-1), capped, with ±50% jitter.
      const raw = Math.min(maxDelayMs, baseDelayMs * 2 ** (attempt - 1));
      const delay = Math.round(raw * (0.5 + Math.random()));
      opts.onRetry?.(attempt, delay, err);
      await sleep(delay);
    }
  }
  throw lastErr;
}

/** Default retryability check for HTTP: retry network errors + 408/429/5xx. */
export function isRetryableHttp(err: unknown): boolean {
  if (err instanceof HttpError) {
    return err.status === 408 || err.status === 429 || err.status >= 500;
  }
  // Non-HttpError (fetch/network/DNS/timeout) — retry.
  return true;
}

/** Error carrying an HTTP status so callers/retry can react to it. */
export class HttpError extends Error {
  constructor(
    public readonly status: number,
    message: string,
    public readonly body?: string,
  ) {
    super(message);
    this.name = "HttpError";
  }
}
