/*---------------------------------------------------------------------------------------------
 * HTTP service wrapper around the geometry extractor.
 *
 * WHY
 *   .NET has no Bentley geometry kernel, so it cannot turn a B-Rep into a mesh. This Node
 *   service opens the iTwin.js backend + a read-only checkpoint ONCE at startup and keeps them
 *   warm, then serves COMPLETE facetted geometry on demand over plain HTTP/JSON. The .NET app
 *   (or anything) calls it with HttpClient — no kernel required on the caller side.
 *
 * ROUTES
 *   GET  /health
 *        -> { status, env, iTwinId, iModelId, changeset }
 *
 *   POST /geometry        (Content-Type: application/json)
 *        body: { "ids": ["0x2000000032b", "0x..."], "tol": 0.01 }
 *           or { "class": "Schema:Class", "limit": 25, "tol": 0.01 }
 *        -> { count, elapsedMs, chordTolerance, elements: [ ElementGeometry, ... ] }
 *
 * RUN
 *   npm run build && npm run serve          (PORT env var, default 3001)
 *
 * NOTE
 *   exportGraphics is a synchronous, CPU-bound native call and Node is single-threaded, so
 *   requests are processed one at a time (serialized). That is exactly what the .NET console
 *   app needs; for high concurrency, run several instances behind a load balancer.
 *--------------------------------------------------------------------------------------------*/
import * as http from "http";

import type { SnapshotDb } from "@itwin/core-backend";

import { config } from "./config";
import {
  extractGeometry,
  listClasses,
  openCheckpoint,
  openCheckpointFor,
  resolveElementIds,
  shutdownHost,
  startupHost,
} from "./extractor";

const PORT = Number(process.env.PORT ?? 3001);
const MAX_BODY_BYTES = 2_000_000; // reject oversized request bodies (2 MB)

interface GeometryRequest {
  ids?: string[];
  class?: string;
  limit?: number;
  tol?: number;
  // Optional iModel TARGET override (validation / other-iModel workflows). When omitted the
  // service uses the default-config iModel (the warm checkpoint). When iModelId is given, a
  // separate read-only checkpoint is opened/cached for that iModel.
  iTwinId?: string;
  iModelId?: string;
  changesetId?: string;
  // For POST /classes: substring filter on the ECClass name (case-insensitive).
  contains?: string;
}

/** Resolve the checkpoint to use for a request: the warm default, or a per-request iModel target.
 *  Returns the db and the changeset id it opened at. */
async function resolveDb(
  defaultDb: SnapshotDb,
  body: GeometryRequest,
): Promise<{
  db: SnapshotDb;
  iTwinId: string;
  iModelId: string;
  changeset: string;
}> {
  if (body.iModelId) {
    const { db, changesetId } = await openCheckpointFor({
      iTwinId: body.iTwinId ?? config.iTwinId,
      iModelId: body.iModelId,
      changesetId: body.changesetId,
    });
    return {
      db,
      iTwinId: body.iTwinId ?? config.iTwinId,
      iModelId: body.iModelId,
      changeset: changesetId,
    };
  }
  return {
    db: defaultDb,
    iTwinId: config.iTwinId,
    iModelId: config.iModelId,
    changeset: defaultDb.changeset.id,
  };
}

// ─────────────────────────────────────────────────────────────────────────────
// Small HTTP helpers
// ─────────────────────────────────────────────────────────────────────────────
function sendJson(
  res: http.ServerResponse,
  status: number,
  body: unknown,
): void {
  const text = JSON.stringify(body);
  res.writeHead(status, {
    "Content-Type": "application/json",
    "Content-Length": Buffer.byteLength(text),
  });
  res.end(text);
}

function readBody(req: http.IncomingMessage): Promise<string> {
  return new Promise((resolve, reject) => {
    let data = "";
    let size = 0;
    req.on("data", (chunk: Buffer) => {
      size += chunk.length;
      if (size > MAX_BODY_BYTES) {
        reject(new Error("Request body too large"));
        req.destroy();
        return;
      }
      data += chunk.toString("utf-8");
    });
    req.on("end", () => resolve(data));
    req.on("error", reject);
  });
}

// ─────────────────────────────────────────────────────────────────────────────
// POST /geometry
// ─────────────────────────────────────────────────────────────────────────────
async function handleGeometry(
  defaultDb: SnapshotDb,
  req: http.IncomingMessage,
  res: http.ServerResponse,
): Promise<void> {
  const raw = await readBody(req);

  let body: GeometryRequest;
  try {
    body = raw ? (JSON.parse(raw) as GeometryRequest) : {};
  } catch {
    return sendJson(res, 400, { error: "Invalid JSON body." });
  }

  if ((!body.ids || body.ids.length === 0) && !body.class) {
    return sendJson(res, 400, {
      error: "Provide 'ids' (string array) or 'class' (string).",
      examples: [
        { ids: ["0x2000000032b", "0x2000000046a"], tol: 0.01 },
        {
          class: "CivilDesignerProductsDynamic:Deck__x005C__Deck",
          limit: 25,
          tol: 0.01,
        },
      ],
    });
  }

  const tol = typeof body.tol === "number" && body.tol > 0 ? body.tol : 0.01;

  const target = await resolveDb(defaultDb, body);

  const started = Date.now();
  const ids = await resolveElementIds(target.db, {
    ids: body.ids,
    className: body.class,
    limit: body.limit,
  });
  const elements = extractGeometry(target.db, ids, tol);
  const elapsedMs = Date.now() - started;

  const withMesh = elements.filter((e) => e.meshes.count > 0).length;
  console.log(
    `[REQ] /geometry  iModel=${target.iModelId}  cs=${target.changeset.slice(0, 8)}  ` +
      `requested=${ids.length}  returned=${elements.length}  withMesh=${withMesh}  tol=${tol}  ${elapsedMs}ms`,
  );

  sendJson(res, 200, {
    count: elements.length,
    elapsedMs,
    chordTolerance: tol,
    iTwinId: target.iTwinId,
    iModelId: target.iModelId,
    changeset: target.changeset,
    elements,
  });
}

// ─────────────────────────────────────────────────────────────
// POST /classes  — discover ECClasses (optionally filtered by substring) in an iModel
// ─────────────────────────────────────────────────────────────
async function handleClasses(
  defaultDb: SnapshotDb,
  req: http.IncomingMessage,
  res: http.ServerResponse,
): Promise<void> {
  const raw = await readBody(req);

  let body: GeometryRequest;
  try {
    body = raw ? (JSON.parse(raw) as GeometryRequest) : {};
  } catch {
    return sendJson(res, 400, { error: "Invalid JSON body." });
  }

  const target = await resolveDb(defaultDb, body);
  const classes = await listClasses(target.db, body.contains);

  console.log(
    `[REQ] /classes   iModel=${target.iModelId}  cs=${target.changeset.slice(0, 8)}  ` +
      `contains=${body.contains ?? "(all)"}  matched=${classes.length}`,
  );

  sendJson(res, 200, {
    iTwinId: target.iTwinId,
    iModelId: target.iModelId,
    changeset: target.changeset,
    count: classes.length,
    classes,
  });
}

// ─────────────────────────────────────────────────────────────────────────────
// Server bootstrap
// ─────────────────────────────────────────────────────────────────────────────
async function main(): Promise<void> {
  console.log("──────────────────────────────────────────────────────────");
  console.log("  iTwin.js Complete Geometry Service");
  console.log("──────────────────────────────────────────────────────────");
  console.log(`  Environment : ${config.env}  (prefix '${config.urlPrefix}')`);
  console.log(`  iTwinId     : ${config.iTwinId}`);
  console.log(`  iModelId    : ${config.iModelId}`);
  console.log(`  Changeset   : ${config.changesetId}`);
  console.log();

  console.log("[INFO] Starting backend host…");
  await startupHost(false);
  console.log("[INFO] Opening read-only checkpoint (warming kernel + cache)…");
  const db = await openCheckpoint();
  console.log(`[INFO] Checkpoint open (changeset ${db.changeset.id}). Ready.`);

  const server = http.createServer((req, res) => {
    // Permissive CORS so local tools / browsers can call it.
    res.setHeader("Access-Control-Allow-Origin", "*");
    res.setHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
    res.setHeader("Access-Control-Allow-Headers", "Content-Type");

    void (async () => {
      try {
        if (req.method === "OPTIONS") {
          res.writeHead(204);
          res.end();
          return;
        }
        const url = (req.url ?? "").split("?")[0];

        if (req.method === "GET" && url === "/health") {
          return sendJson(res, 200, {
            status: "ok",
            env: config.env,
            iTwinId: config.iTwinId,
            iModelId: config.iModelId,
            changeset: db.changeset.id,
          });
        }

        if (req.method === "POST" && url === "/geometry") {
          return await handleGeometry(db, req, res);
        }

        if (req.method === "POST" && url === "/classes") {
          return await handleClasses(db, req, res);
        }

        sendJson(res, 404, {
          error: "Not found.",
          routes: ["GET /health", "POST /geometry", "POST /classes"],
        });
      } catch (err) {
        console.error("[ERROR]", err);
        sendJson(res, 500, {
          error: err instanceof Error ? err.message : String(err),
        });
      }
    })();
  });

  server.listen(PORT, () => {
    console.log(`[INFO] Listening on http://localhost:${PORT}`);
    console.log(`       GET  /health`);
    console.log(`       POST /geometry   { "ids": ["0x..."], "tol": 0.01 }`);
    console.log("       (Ctrl+C to stop)");
  });

  // Graceful shutdown.
  let stopping = false;
  const stop = async (signal: string): Promise<void> => {
    if (stopping) return;
    stopping = true;
    console.log(`\n[INFO] ${signal} received — shutting down…`);
    server.close();
    await shutdownHost();
    process.exit(0);
  };
  process.on("SIGINT", () => void stop("SIGINT"));
  process.on("SIGTERM", () => void stop("SIGTERM"));
}

main().catch((err) => {
  console.error("[FATAL]", err);
  process.exitCode = 1;
});
