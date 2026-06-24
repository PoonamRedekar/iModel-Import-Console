/*---------------------------------------------------------------------------------------------
 * Shared geometry-extraction core (agent runtime).
 *
 * Owns the iTwin.js backend lifecycle (IModelHost + read-only checkpoints) and the
 * exportGraphics faceting logic. The agent's geometry service (services/geometry.ts) imports
 * from here, so there is exactly ONE implementation of "open the iModel once, turn a B-Rep
 * into a mesh".
 *
 * The host + checkpoint are opened lazily and cached (singleton) so the long-running agent
 * stays warm and only pays the auth/open cost once.
 *--------------------------------------------------------------------------------------------*/
import * as fs from "fs";
import * as path from "path";

import {
  ExportGraphics,
  ExportGraphicsInfo,
  ExportGraphicsLines,
  ExportGraphicsMesh,
  ExportLinesInfo,
  ExportPartInstanceInfo,
  IModelDb,
  IModelHost,
  SnapshotDb,
} from "@itwin/core-backend";
import { DbResult, Logger, LogLevel } from "@itwin/core-bentley";
import {
  GeometricElement3dProps,
  GeometryStreamProps,
} from "@itwin/core-common";
import { BackendIModelsAccess } from "@itwin/imodels-access-backend";
import { IModelsClient } from "@itwin/imodels-client-authoring";
import { IModelJson } from "@itwin/core-geometry";
import { ServiceAuthorizationClient } from "@itwin/service-authorization";

import { config } from "./config";

// ─────────────────────────────────────────────────────────────────────────────
// Output shapes (also the JSON contract returned by the HTTP service)
// ─────────────────────────────────────────────────────────────────────────────
export interface MeshOut {
  pointCount: number;
  triangleCount: number;
  isTwoSided: boolean;
  /** iModel-JSON IndexedPolyface: point[], pointIndex[], normal[], param[]. */
  iModelJson: unknown;
}

export interface LineOut {
  pointCount: number;
  segmentCount: number;
  /** XYZXYZ… world-coordinate vertices. */
  points: number[];
  /** Index pairs (every two indices = one segment). */
  indices: number[];
}

export interface PartRef {
  partId: string;
  /** Row-major 4x3 instance transform, or null. */
  transform: number[] | null;
}

export interface StreamSummary {
  entryCount: number;
  entryTypes: string[];
}

export interface ElementGeometry {
  elementId: string;
  classFullName: string;
  userLabel: string | null;
  category: string;
  model: string;
  placement: unknown;
  geometryStreamSummary: StreamSummary;
  meshes: {
    count: number;
    totalPoints: number;
    totalTriangles: number;
    chordTolerance: number;
    polyfaces: MeshOut[];
  };
  lines: {
    count: number;
    totalSegments: number;
    segments: LineOut[];
  };
  partReferences: PartRef[];
}

// ─────────────────────────────────────────────────────────────────────────────
// Helpers
// ─────────────────────────────────────────────────────────────────────────────

/** Summarize the geometry stream: which primitive types are present and how many entries. */
function summarizeStream(geom?: GeometryStreamProps): StreamSummary {
  const types = new Set<string>();
  let count = 0;
  if (Array.isArray(geom)) {
    for (const entry of geom) {
      count++;
      for (const key of Object.keys(entry)) types.add(key);
    }
  }
  return { entryCount: count, entryTypes: [...types] };
}

/** Serialize one exported mesh into a compact summary + iModel-JSON IndexedPolyface. */
function serializeMesh(mesh: ExportGraphicsMesh): MeshOut {
  const pointCount = mesh.points.length / 3;
  const triangleCount = mesh.indices.length / 3;
  const polyface = ExportGraphics.convertToIndexedPolyface(mesh);
  return {
    pointCount,
    triangleCount,
    isTwoSided: mesh.isTwoSided,
    iModelJson: IModelJson.Writer.toIModelJson(polyface),
  };
}

/** Serialize one exported line set (XYZ points + segment index pairs). */
function serializeLines(lines: ExportGraphicsLines): LineOut {
  return {
    pointCount: lines.points.length / 3,
    segmentCount: lines.indices.length / 2,
    points: Array.from(lines.points),
    indices: Array.from(lines.indices),
  };
}

// ─────────────────────────────────────────────────────────────────────────────
// Backend lifecycle (singleton — opened once, kept warm)
// ─────────────────────────────────────────────────────────────────────────────
let _hostStarted = false;
let _db: SnapshotDb | undefined;
let _authClient: ServiceAuthorizationClient | undefined;

/** Additional read-only checkpoints for OTHER iModels (validation/other-iModel workflows),
 *  keyed by `${iModelId}:${changesetId}`. The default-config iModel keeps its own warm
 *  singleton above; this cache never touches it. */
const _dbCache = new Map<string, SnapshotDb>();

/** Start IModelHost with iModelHub access, pointed at the configured environment.
 *  Safe to call multiple times — only the first call does work. */
export async function startupHost(verbose = false): Promise<void> {
  if (_hostStarted) return;

  Logger.initializeToConsole();
  Logger.setLevelDefault(verbose ? LogLevel.Trace : LogLevel.Error);

  // Service auth (client-credentials) — same client as the .NET app.
  _authClient = new ServiceAuthorizationClient({
    clientId: config.clientId,
    clientSecret: config.clientSecret,
    scope: config.scope,
    authority: config.authority,
  });

  // IMPORTANT: point the iModels client at THIS environment's API host. The client does not
  // honour IMJS_URL_PREFIX and otherwise defaults to production, which would reject a QA token.
  //
  // Cache dir: honour ITWIN_CACHE_DIR when set (the Docker image points it at a writable /cache
  // owned by the non-root user). Fall back to a local .cache beside the package for host/dev runs
  // — under /app the non-root container user cannot create .cache, which raised EACCES.
  const cacheDir = process.env.ITWIN_CACHE_DIR?.trim()
    ? process.env.ITWIN_CACHE_DIR.trim()
    : path.join(__dirname, "..", ".cache");
  fs.mkdirSync(cacheDir, { recursive: true });
  const iModelsClient = new IModelsClient({
    api: { baseUrl: `${config.apiBaseUrl}/imodels` },
  });

  await IModelHost.startup({
    authorizationClient: _authClient,
    hubAccess: new BackendIModelsAccess(iModelsClient),
    cacheDir,
  });

  _hostStarted = true;
}

/** Open (or return the already-open) read-only V2 checkpoint. Streams blocks on demand from
 *  cloud storage — no full briefcase download, only read access required. */
export async function openCheckpoint(): Promise<SnapshotDb> {
  if (_db?.isOpen) return _db;
  if (!_authClient)
    throw new Error("startupHost() must be called before openCheckpoint().");

  // Sanity-check auth early (openCheckpoint uses IModelHost.authorizationClient internally).
  await _authClient.getAccessToken();

  _db = await SnapshotDb.openCheckpoint({
    iTwinId: config.iTwinId,
    iModelId: config.iModelId,
    changeset: { id: config.changesetId },
  });
  return _db;
}

/** Build the Authorization header value from the service auth client. */
async function authHeader(): Promise<string> {
  if (!_authClient) throw new Error("startupHost() must be called first.");
  const t = await _authClient.getAccessToken();
  return t.startsWith("Bearer") ? t : `Bearer ${t}`;
}

/** Query the iModels API for the latest changeset id of an iModel ("" if it has none/baseline). */
export async function getLatestChangesetId(iModelId: string): Promise<string> {
  const url = `${config.apiBaseUrl}/imodels/${iModelId}/changesets?$orderBy=index+desc&$top=1`;
  const resp = await fetch(url, {
    headers: {
      Authorization: await authHeader(),
      Accept: "application/vnd.bentley.itwin-platform.v2+json",
    },
  });
  if (!resp.ok)
    throw new Error(
      `changesets query failed (${resp.status}) for iModel ${iModelId}`,
    );
  const j = (await resp.json()) as { changesets?: Array<{ id?: string }> };
  return j.changesets?.[0]?.id ?? "";
}

/** Open (and cache) a read-only checkpoint for an ARBITRARY iModel. The default-config iModel
 *  reuses the warm singleton; any other iModel gets its own cached checkpoint. When changesetId
 *  is omitted/empty, the latest changeset is resolved automatically.
 *  Returns the open db plus the actual changeset id it opened at. */
export async function openCheckpointFor(key: {
  iTwinId: string;
  iModelId: string;
  changesetId?: string;
}): Promise<{ db: SnapshotDb; changesetId: string }> {
  if (!_authClient)
    throw new Error("startupHost() must be called before openCheckpointFor().");

  // Default-config iModel → reuse the warm singleton (don't double-open).
  let changesetId = key.changesetId ?? "";
  if (
    key.iModelId === config.iModelId &&
    (changesetId === "" || changesetId === config.changesetId)
  ) {
    const db = await openCheckpoint();
    return { db, changesetId: db.changeset.id };
  }

  if (!changesetId) changesetId = await getLatestChangesetId(key.iModelId);

  const cacheKey = `${key.iModelId}:${changesetId}`;
  const cached = _dbCache.get(cacheKey);
  if (cached?.isOpen) return { db: cached, changesetId };

  await _authClient.getAccessToken(); // sanity-check auth early
  const db = await SnapshotDb.openCheckpoint({
    iTwinId: key.iTwinId,
    iModelId: key.iModelId,
    changeset: { id: changesetId },
  });
  _dbCache.set(cacheKey, db);
  return { db, changesetId };
}

/**
 * Facet the given elements with the native kernel and return complete geometry per element.
 *
 * exportGraphics is a single batched native call; one element can yield several meshes (per
 * color/material), so results are grouped by elementId. Line graphics (sheet/wire bodies) and
 * GeometryPart references are captured too, so nothing is silently missed.
 */
export function extractGeometry(
  db: IModelDb,
  ids: string[],
  tol: number,
): ElementGeometry[] {
  const meshesByElement = new Map<string, ExportGraphicsMesh[]>();
  const linesByElement = new Map<string, ExportGraphicsLines[]>();
  const partInstances: ExportPartInstanceInfo[] = [];

  const status = db.exportGraphics({
    elementIdArray: ids,
    chordTol: tol,
    partInstanceArray: partInstances,
    onGraphics: (info: ExportGraphicsInfo) => {
      const arr = meshesByElement.get(info.elementId) ?? [];
      arr.push(info.mesh);
      meshesByElement.set(info.elementId, arr);
    },
    onLineGraphics: (info: ExportLinesInfo) => {
      const arr = linesByElement.get(info.elementId) ?? [];
      arr.push(info.lines);
      linesByElement.set(info.elementId, arr);
    },
  });
  if (status !== DbResult.BE_SQLITE_OK)
    Logger.logWarning("extractor", `exportGraphics returned status ${status}`);

  const out: ElementGeometry[] = [];
  for (const id of ids) {
    let props: GeometricElement3dProps;
    try {
      props = db.elements.getElementProps<GeometricElement3dProps>({
        id,
        wantGeometry: true,
        wantBRepData: false,
      });
    } catch (err) {
      Logger.logWarning(
        "extractor",
        `cannot load props for ${id}: ${String(err)}`,
      );
      continue;
    }

    const streamSummary = summarizeStream(props.geom);
    const polyfaces = (meshesByElement.get(id) ?? []).map(serializeMesh);
    const totalPoints = polyfaces.reduce((s, m) => s + m.pointCount, 0);
    const totalTriangles = polyfaces.reduce((s, m) => s + m.triangleCount, 0);

    const segments = (linesByElement.get(id) ?? []).map(serializeLines);
    const totalSegments = segments.reduce((s, l) => s + l.segmentCount, 0);

    const partReferences: PartRef[] = partInstances
      .filter((p) => p.partInstanceId === id)
      .map((p) => ({
        partId: p.partId,
        transform: p.transform ? Array.from(p.transform) : null,
      }));

    out.push({
      elementId: id,
      classFullName: props.classFullName,
      userLabel: props.userLabel ?? null,
      category: props.category,
      model: props.model,
      placement: props.placement ?? null,
      geometryStreamSummary: streamSummary,
      meshes: {
        count: polyfaces.length,
        totalPoints,
        totalTriangles,
        chordTolerance: tol,
        polyfaces,
      },
      lines: {
        count: segments.length,
        totalSegments,
        segments,
      },
      partReferences,
    });
  }
  return out;
}

/** Close the checkpoint and shut down IModelHost. */
export async function shutdownHost(): Promise<void> {
  if (_db?.isOpen) _db.close();
  _db = undefined;
  for (const db of _dbCache.values()) {
    if (db.isOpen) db.close();
  }
  _dbCache.clear();
  if (_hostStarted) {
    await IModelHost.shutdown();
    _hostStarted = false;
  }
}
