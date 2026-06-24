/*---------------------------------------------------------------------------------------------
 * Element-level property retrieval.
 *
 * Discovers property "kinds" for a class from the iModel's ECDbMeta, then builds and runs a
 * value query for the requested mapped properties (struct/navigation/point handling mirrors
 * the .NET ECSqlQueryBuilder). Returns one record per element keyed by ECInstanceId.
 *
 * If no property list is supplied (lite/local runs), we fall back to getElementProps so the
 * agent still returns useful data without a mapping-derived spec.
 *--------------------------------------------------------------------------------------------*/
import type { IModelDb } from "@itwin/core-backend";
import type { GeometricElement3dProps } from "@itwin/core-common";

import { buildElementQuery, buildPropertyMetadataQuery } from "./ecsql-queries";
import { queryRows } from "./query-runner";

/** Map of elementId → { propName: value|null }. */
export type ElementPropertyMap = Map<string, Record<string, string | null>>;

/** Discover element-level property kinds for a class from ECDbMeta. */
export async function discoverPropertyKinds(
  db: IModelDb,
  schema: string,
  className: string,
): Promise<Map<string, number>> {
  const kinds = new Map<string, number>();
  const rows = await queryRows(
    db,
    buildPropertyMetadataQuery(schema, className),
    ["PropertyName", "PropertyKind", "PrimitiveType"],
  );
  for (const r of rows) {
    const name = r.PropertyName;
    const kind = Number(r.PropertyKind);
    if (name && Number.isFinite(kind)) kinds.set(name, kind);
  }
  return kinds;
}

/** Retrieve element-level property values for a class. */
export async function getElementProperties(
  db: IModelDb,
  schema: string,
  className: string,
  requestedProps: string[],
  limit: number,
): Promise<ElementPropertyMap> {
  const result: ElementPropertyMap = new Map();

  // No mapped property list → fall back to full element props per id is done by the caller;
  // here we just return an empty map so the geometry/aspect paths still run.
  if (!requestedProps || requestedProps.length === 0) return result;

  const kinds = await discoverPropertyKinds(db, schema, className);
  const { query, outputNames } = buildElementQuery(
    schema,
    className,
    requestedProps,
    kinds,
    limit,
  );
  const rows = await queryRows(db, query, outputNames);

  for (const row of rows) {
    const id = row.ECInstanceId;
    if (!id) continue;
    const { ECInstanceId, ...rest } = row;
    result.set(normalizeId(id), rest);
  }
  return result;
}

/** Lite fallback: read the full property bag for specific ids via getElementProps. */
export function getFullElementProps(
  db: IModelDb,
  ids: string[],
): ElementPropertyMap {
  const result: ElementPropertyMap = new Map();
  for (const id of ids) {
    try {
      const props = db.elements.getElementProps<GeometricElement3dProps>({
        id,
        wantGeometry: false,
        wantBRepData: false,
      });
      const rec: Record<string, string | null> = {};
      for (const [k, v] of Object.entries(
        props as unknown as Record<string, unknown>,
      )) {
        if (v === null || v === undefined) {
          rec[k] = null;
        } else if (typeof v === "object") {
          rec[k] = JSON.stringify(v);
        } else {
          rec[k] = String(v);
        }
      }
      result.set(normalizeId(id), rec);
    } catch {
      // skip unreadable element
    }
  }
  return result;
}

/** Normalize element id to canonical lowercase hex. */
export function normalizeId(id: string): string {
  try {
    return `0x${BigInt(id).toString(16)}`;
  } catch {
    return id.trim().toLowerCase();
  }
}
