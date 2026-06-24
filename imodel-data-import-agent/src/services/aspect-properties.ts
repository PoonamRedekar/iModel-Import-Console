/*---------------------------------------------------------------------------------------------
 * Aspect-level property retrieval.
 *
 * Two-phase, mirroring the .NET pipeline:
 *   1. Discover aspect classes attached to a class (unique + multi), with their ClassIds.
 *   2. For each aspect class, discover property kinds, then query Element.Id + requested
 *      aspect properties. Results are merged per element (later aspect classes win on key
 *      collision, matching the .NET dictionary-merge behaviour).
 *
 * The agent receives the desired aspect classes / properties from the JobSpec. If none are
 * supplied it auto-discovers and pulls every aspect property it finds.
 *--------------------------------------------------------------------------------------------*/
import type { IModelDb } from "@itwin/core-backend";

import {
  buildAspectDiscoveryQuery,
  buildAspectPropertyMetadataQueryByClassId,
  buildAspectQuery,
} from "./ecsql-queries";
import { normalizeId } from "./element-properties";
import { queryRows } from "./query-runner";

export interface AspectClassRef {
  schema: string;
  className: string;
  classId: string;
}

/** Map of elementId → { aspectPropName: value|null }. */
export type AspectPropertyMap = Map<string, Record<string, string | null>>;

/** Discover aspect classes (unique + multi) attached to elements of a class. */
export async function discoverAspectClasses(
  db: IModelDb,
  schema: string,
  className: string,
): Promise<AspectClassRef[]> {
  const rows = await queryRows(
    db,
    buildAspectDiscoveryQuery(schema, className),
    ["AspectSchemaName", "AspectClassName", "AspectClassId"],
  );
  const out: AspectClassRef[] = [];
  for (const r of rows) {
    if (r.AspectSchemaName && r.AspectClassName && r.AspectClassId) {
      out.push({
        schema: r.AspectSchemaName,
        className: r.AspectClassName,
        classId: r.AspectClassId,
      });
    }
  }
  return out;
}

/** Property kinds + names for a single aspect class. */
async function getAspectPropertyKinds(
  db: IModelDb,
  classId: string,
): Promise<Map<string, number>> {
  const kinds = new Map<string, number>();
  const rows = await queryRows(
    db,
    buildAspectPropertyMetadataQueryByClassId(classId),
    ["PropertyName", "DisplayLabel", "PrimitiveType", "PropertyKind"],
  );
  for (const r of rows) {
    const name = r.PropertyName;
    const kind = Number(r.PropertyKind);
    if (name && Number.isFinite(kind)) kinds.set(name, kind);
  }
  return kinds;
}

/** Union of all aspect property names attached to a class (across every aspect class).
 *  Used by the agent to decide which mapped names are aspect-level vs element-level. */
export async function discoverAspectPropertyNames(
  db: IModelDb,
  elementSchema: string,
  elementClassName: string,
): Promise<Set<string>> {
  const names = new Set<string>();
  const refs = await discoverAspectClasses(db, elementSchema, elementClassName);
  for (const ref of refs) {
    const kinds = await getAspectPropertyKinds(db, ref.classId);
    for (const k of kinds.keys()) names.add(k);
  }
  return names;
}

/**
 * Retrieve aspect property values for a class, merged per element.
 *
 * @param wantedProps  Aspect property names from the JobSpec. Empty = take all discovered.
 * @param wantedClasses Fully-qualified aspect classes ("Schema:Class") to limit to. Empty = all.
 */
export async function getAspectProperties(
  db: IModelDb,
  elementSchema: string,
  elementClassName: string,
  wantedProps: string[],
  wantedClasses: string[],
  limit: number,
): Promise<AspectPropertyMap> {
  const merged: AspectPropertyMap = new Map();

  const discovered = await discoverAspectClasses(
    db,
    elementSchema,
    elementClassName,
  );
  if (discovered.length === 0) return merged;

  const wantedClassSet = new Set(wantedClasses.map((c) => c.toLowerCase()));
  const wantedPropSet = new Set(wantedProps.map((p) => p.toLowerCase()));

  for (const aspect of discovered) {
    const fq = `${aspect.schema}:${aspect.className}`;
    if (wantedClassSet.size > 0 && !wantedClassSet.has(fq.toLowerCase()))
      continue;

    const kinds = await getAspectPropertyKinds(db, aspect.classId);
    let propNames = [...kinds.keys()];
    if (wantedPropSet.size > 0) {
      propNames = propNames.filter((p) => wantedPropSet.has(p.toLowerCase()));
    }
    if (propNames.length === 0) continue;

    const { query, outputNames } = buildAspectQuery(
      aspect.schema,
      aspect.className,
      propNames,
      kinds,
      limit * 2,
      elementSchema,
      elementClassName,
    );

    const rows = await queryRows(db, query, outputNames);
    for (const row of rows) {
      const eid = row.elementId;
      if (!eid) continue;
      const key = normalizeId(eid);
      const existing = merged.get(key) ?? {};
      for (const pn of propNames) {
        if (pn in row) existing[pn] = row[pn];
      }
      merged.set(key, existing);
    }
  }

  return merged;
}
