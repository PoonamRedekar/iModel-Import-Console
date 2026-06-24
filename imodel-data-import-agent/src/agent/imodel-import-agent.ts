/*---------------------------------------------------------------------------------------------
 * iModel Data Import Service — Job Framework agent.
 *
 * This is the registered Job Framework agent (see deploy/job-framework/agent-job-registration.yaml).
 * The framework starts the container and injects job parameters; the agent:
 *
 *   1. Resolves the JobSpec (file / env / CLI).
 *   2. Opens a read-only checkpoint for the target iModel.
 *   3. For each mapped class, pages through elements and extracts
 *        element properties + aspect properties + geolocated geometry.
 *   4. POSTs each page as a StagingBatch to the DImES staging API (the ONLY data sink — the
 *        agent holds no database connection).
 *   5. Reports progress and final completion to the Job Framework.
 *
 * _computeAgent() is the core processing routine (named to match the changed-elements
 * reference); runAgent() is the lifecycle wrapper (host startup/shutdown + status); main()
 * is the container entrypoint.
 *--------------------------------------------------------------------------------------------*/
import type { IModelDb } from "@itwin/core-backend";

import type {
  ClassSpec,
  FeatureGeometry,
  FeatureRecord,
  JobSpec,
  StagingBatch,
} from "./contracts";
import { resolveJobSpec } from "./job-context";
import { openCheckpointFor, shutdownHost, startupHost } from "../extractor";
import { DimesStagingClient } from "../clients/dimes-staging-client";
import { JobStatusClient } from "../clients/job-status-client";
import {
  discoverAspectPropertyNames,
  getAspectProperties,
} from "../services/aspect-properties";
import {
  discoverPropertyKinds,
  getElementProperties,
  getFullElementProps,
  normalizeId,
  type ElementPropertyMap,
} from "../services/element-properties";
import { buildGeometries } from "../services/geometry";
import { GeoTransformer } from "../services/geo";
import { queryArrays } from "../services/query-runner";

const chunk = <T>(arr: T[], size: number): T[][] => {
  const out: T[][] = [];
  for (let i = 0; i < arr.length; i += size) out.push(arr.slice(i, i + size));
  return out;
};

/** Resolve the schema for a leaf class name by sampling the iModel. */
async function resolveSchema(
  db: IModelDb,
  className: string,
  hint?: string,
): Promise<string> {
  if (hint && hint.trim()) return hint.trim();
  const rows = await queryArrays(
    db,
    `SELECT DISTINCT ec_classname(e.ECClassId,'s') AS s FROM bis.GeometricElement3d e ` +
      `WHERE ec_classname(e.ECClassId,'c') = '${className}' LIMIT 1`,
  );
  return rows.length > 0 && rows[0][0] ? String(rows[0][0]) : "BisCore";
}

/** All element ids of a class (canonical hex), unpaged. */
async function getAllElementIds(
  db: IModelDb,
  schema: string,
  className: string,
): Promise<string[]> {
  const rows = await queryArrays(
    db,
    `SELECT ECInstanceId FROM [${schema}].[${className}]`,
  );
  return rows.map((r) => normalizeId(String(r[0]))).filter(Boolean);
}

/** Build the FeatureRecord[] for one page of element ids. */
function assembleFeatures(
  pageIds: string[],
  classFullName: string,
  elemProps: ElementPropertyMap,
  aspectProps: Map<string, Record<string, string | null>>,
  geometries: Map<string, FeatureGeometry | null>,
): FeatureRecord[] {
  const features: FeatureRecord[] = [];
  for (const id of pageIds) {
    const key = normalizeId(id);
    const properties = elemProps.get(key) ?? {};
    const aspects = aspectProps.get(key) ?? {};
    const userLabel = properties.UserLabel ?? properties.userLabel ?? null;
    features.push({
      elementId: key,
      classFullName,
      userLabel,
      properties,
      aspectProperties: aspects,
      geometry: geometries.get(key) ?? null,
    });
  }
  return features;
}

/** Process a single class: page through elements, extract, push, report. */
async function processClass(
  db: IModelDb,
  spec: JobSpec,
  cls: ClassSpec,
  geo: GeoTransformer,
  dimes: DimesStagingClient,
  status: JobStatusClient,
): Promise<{ processed: number; total: number }> {
  const schema = await resolveSchema(db, cls.className, cls.schema);
  const classFullName = `${schema}:${cls.className}`;
  const allIds = await getAllElementIds(db, schema, cls.className);
  const total = allIds.length;
  console.error(
    `[agent] ${classFullName}: ${total} element(s), pageSize=${spec.pageSize}`,
  );

  if (total === 0) return { processed: 0, total: 0 };

  // ── Split mapped properties into element-level vs aspect-level (migrated STEP 1b) ──
  // The client passes a flat list of mapped source names; we classify each using iModel
  // metadata. A name's "base" (before the first underscore) is matched against element
  // property kinds first, then aspect property names; unknowns default to element (best effort).
  const mapped = cls.properties ?? [];
  const elementProps: string[] = [];
  const aspectProps: string[] = [];
  if (mapped.length > 0) {
    const elementKinds = await discoverPropertyKinds(db, schema, cls.className);
    const aspectNames = await discoverAspectPropertyNames(
      db,
      schema,
      cls.className,
    );
    for (const p of mapped) {
      const base = p.includes("_") ? p.split("_")[0] : p;
      if (elementKinds.has(base)) elementProps.push(p);
      else if (aspectNames.has(base)) aspectProps.push(p);
      else elementProps.push(p);
    }
    console.error(
      `[agent]   mapped split → element=${elementProps.length} aspect=${aspectProps.length}`,
    );
  }

  const pages = chunk(allIds, spec.pageSize);
  let processed = 0;

  for (let pageIndex = 0; pageIndex < pages.length; pageIndex++) {
    const pageIds = pages[pageIndex];
    const isLast = pageIndex === pages.length - 1;

    // ── Element properties (mapped subset, or full fallback when spec has none) ──
    let elemProps: ElementPropertyMap;
    if (elementProps.length > 0) {
      elemProps = await getElementProperties(
        db,
        schema,
        cls.className,
        elementProps,
        total,
      );
      // Restrict to this page's ids (the value query returns the whole class).
      elemProps = filterMap(elemProps, pageIds);
    } else if (mapped.length === 0) {
      elemProps = getFullElementProps(db, pageIds);
    } else {
      elemProps = new Map();
    }

    // ── Aspect properties ──
    // When mapped names were supplied, only fetch the aspect-classified ones (skip if none).
    // When no mapped list was supplied (lite mode), auto-discover and pull all aspects.
    let aspectMap = new Map<string, Record<string, string | null>>();
    if (mapped.length === 0 || aspectProps.length > 0) {
      aspectMap = await getAspectProperties(
        db,
        schema,
        cls.className,
        aspectProps,
        cls.aspectClasses ?? [],
        total,
      );
      aspectMap = filterMap(aspectMap, pageIds);
    }

    // ── Geometry (geolocated WKT) ──
    const geometries = buildGeometries(
      db,
      pageIds,
      spec.geometryMode,
      spec.chordTolerance,
      geo,
    );

    // ── Assemble + push batch ──
    const features = assembleFeatures(
      pageIds,
      classFullName,
      elemProps,
      aspectMap,
      geometries,
    );
    const batch: StagingBatch = {
      jobId: spec.jobId,
      iTwinId: spec.iTwinId,
      iModelId: spec.iModelId,
      changesetId: spec.changesetId,
      className: cls.className,
      page: { index: pageIndex, size: pageIds.length, isLast },
      features,
    };

    const result = await dimes.postBatch(batch);
    processed += pageIds.length;
    console.error(
      `[agent]   page ${pageIndex + 1}/${pages.length} → staged=${result.staged} ` +
        `geom=${result.geometriesStaged} skipped=${result.skipped}`,
    );

    await status.progress({
      className: cls.className,
      processed,
      total,
      page: pageIndex,
    });
  }

  return { processed, total };
}

/** Core processing routine (matches the changed-elements `_computeAgent` naming). */
export async function _computeAgent(
  db: IModelDb,
  spec: JobSpec,
  dimes: DimesStagingClient,
  status: JobStatusClient,
): Promise<{ processed: number; total: number }> {
  const geo = new GeoTransformer(db);
  let processed = 0;
  let total = 0;

  for (const cls of spec.classes) {
    const r = await processClass(db, spec, cls, geo, dimes, status);
    processed += r.processed;
    total += r.total;
  }
  return { processed, total };
}

/** Lifecycle wrapper: host startup/shutdown + status completion + error handling. */
export async function runAgent(spec: JobSpec): Promise<void> {
  const dimes = new DimesStagingClient({
    baseUrl: spec.dimesStagingUrl,
    accessToken: process.env.DIMES_TOKEN,
  });
  const status = new JobStatusClient({
    jobId: spec.jobId,
    baseUrl: spec.jobStatusUrl,
    accessToken: process.env.JOB_STATUS_TOKEN,
  });

  let processed = 0;
  let total = 0;
  try {
    await status.progress({ processed: 0, total: 0, message: "starting" });

    if (!(await dimes.health())) {
      console.error(
        `[agent] WARNING: DImES staging health check failed at ${spec.dimesStagingUrl}`,
      );
    }

    await startupHost(false);
    const { db, changesetId } = await openCheckpointFor({
      iTwinId: spec.iTwinId,
      iModelId: spec.iModelId,
      changesetId: spec.changesetId,
    });
    spec.changesetId = changesetId; // record the resolved changeset for batches
    console.error(
      `[agent] checkpoint open (changeset ${changesetId}). Processing ${spec.classes.length} class(es).`,
    );

    const r = await _computeAgent(db, spec, dimes, status);
    processed = r.processed;
    total = r.total;

    await status.complete(processed, total);
    console.error(`[agent] DONE — ${processed}/${total} element(s) staged.`);
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err);
    await status.complete(processed, total, msg);
    throw err;
  } finally {
    await shutdownHost();
  }
}

/** Keep only map entries whose key is in `ids` (normalized). */
function filterMap<V>(map: Map<string, V>, ids: string[]): Map<string, V> {
  const keep = new Set(ids.map(normalizeId));
  const out = new Map<string, V>();
  for (const [k, v] of map) if (keep.has(k)) out.set(k, v);
  return out;
}

// ── Container entrypoint ──────────────────────────────────────────────────────
async function main(): Promise<void> {
  const spec = resolveJobSpec();
  console.error("──────────────────────────────────────────────────────────");
  console.error("  iModel Data Import Service — Agent");
  console.error("──────────────────────────────────────────────────────────");
  console.error(`  Job        : ${spec.jobId}`);
  console.error(`  iTwin      : ${spec.iTwinId}`);
  console.error(`  iModel     : ${spec.iModelId}`);
  console.error(`  Changeset  : ${spec.changesetId || "(latest)"}`);
  console.error(`  Env        : ${spec.environment}`);
  console.error(`  Geometry   : ${spec.geometryMode}`);
  console.error(`  Page size  : ${spec.pageSize}`);
  console.error(
    `  Classes    : ${spec.classes.map((c) => c.className).join(", ")}`,
  );
  console.error(`  DImES URL  : ${spec.dimesStagingUrl}`);
  console.error("──────────────────────────────────────────────────────────");

  await runAgent(spec);
}

// Only auto-run when invoked directly (not when imported by tests).
if (require.main === module) {
  main().catch((err) => {
    console.error("[FATAL]", err);
    process.exitCode = 1;
  });
}
