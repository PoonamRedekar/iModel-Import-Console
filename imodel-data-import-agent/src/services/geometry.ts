/*---------------------------------------------------------------------------------------------
 * Geometry orchestration — produce one WGS84 WKT geometry per element.
 *
 * Modes (from JobSpec.geometryMode):
 *   "point"        → placement origin → POINT                (default, cheapest)
 *   "2d-footprint" → line graphics → LINESTRING/MULTILINESTRING;
 *                    else placement origin+bbox+yaw → POLYGON rectangle;
 *                    else placement origin → POINT
 *   "none"         → no geometry
 *
 * All output is geolocated to WGS84 (EPSG:4326) via the synchronous ECEF transform, mirroring
 * the proven coordinate-transformer used elsewhere in this repo. WKT coordinates are "lon lat".
 *--------------------------------------------------------------------------------------------*/
import type { IModelDb } from "@itwin/core-backend";
import type {
  GeometricElement3dProps,
  Placement3dProps,
} from "@itwin/core-common";

import type { FeatureGeometry, GeometryMode } from "../agent/contracts";
import { extractGeometry, type LineOut } from "../extractor";
import { normalizeId } from "./element-properties";
import { GeoTransformer, type Wgs84Point } from "./geo";

type XYZ = [number, number, number];

const fmt = (n: number): string => n.toFixed(8);
const ring = (pts: Wgs84Point[]): string =>
  pts.map((p) => `${fmt(p.lon)} ${fmt(p.lat)}`).join(", ");

/** Accept {x,y,z} or [x,y,z] origin/bbox forms. */
function xyz(v: unknown): XYZ {
  if (Array.isArray(v))
    return [Number(v[0]) || 0, Number(v[1]) || 0, Number(v[2]) || 0];
  if (v && typeof v === "object") {
    const o = v as Record<string, unknown>;
    return [Number(o.x) || 0, Number(o.y) || 0, Number(o.z) || 0];
  }
  return [0, 0, 0];
}

function readPlacement(db: IModelDb, id: string): Placement3dProps | undefined {
  try {
    const props = db.elements.getElementProps<GeometricElement3dProps>({
      id,
      wantGeometry: false,
      wantBRepData: false,
    });
    return props.placement;
  } catch {
    return undefined;
  }
}

/** Origin → POINT. */
function pointFromOrigin(
  pl: Placement3dProps | undefined,
  geo: GeoTransformer,
): FeatureGeometry | null {
  if (!pl?.origin) return null;
  const [x, y, z] = xyz(pl.origin);
  const p = geo.transformPoint(x, y, z);
  if (!p) return null;
  return {
    type: "POINT",
    wkt: `POINT(${fmt(p.lon)} ${fmt(p.lat)})`,
    source: "point→origin",
  };
}

/** Origin + bbox (local) + yaw → 4 world-space corners → POLYGON rectangle. */
function polygonFromBBox(
  pl: Placement3dProps | undefined,
  geo: GeoTransformer,
): FeatureGeometry | null {
  if (!pl?.origin || !pl.bbox) return null;
  const [ox, oy] = xyz(pl.origin);
  const yawDeg = (pl.angles as { yaw?: number } | undefined)?.yaw ?? 0;
  const [lowX, lowY] = xyz(pl.bbox.low);
  const [highX, highY] = xyz(pl.bbox.high);
  if (![lowX, lowY, highX, highY].every(Number.isFinite)) return null;

  const yaw = (yawDeg * Math.PI) / 180;
  const cos = Math.cos(yaw);
  const sin = Math.sin(yaw);
  // Local rectangle corners (CCW) rotated by yaw, then translated by origin.
  const local: Array<[number, number]> = [
    [lowX, lowY],
    [highX, lowY],
    [highX, highY],
    [lowX, highY],
  ];
  const world: XYZ[] = local.map(([lx, ly]) => [
    ox + lx * cos - ly * sin,
    oy + lx * sin + ly * cos,
    0,
  ]);
  const wgs = geo.transformPoints(world);
  if (!wgs || wgs.length < 3) return null;
  const closed = [...wgs, wgs[0]];
  return {
    type: "POLYGON",
    wkt: `POLYGON((${ring(closed)}))`,
    source: "brep→bbox",
  };
}

/** Chain exported line segments (index pairs) into ordered polylines. */
function chainPolylines(line: LineOut): XYZ[][] {
  const pts: XYZ[] = [];
  for (let i = 0; i + 2 < line.points.length + 1; i += 3) {
    pts.push([line.points[i], line.points[i + 1], line.points[i + 2]]);
  }
  // adjacency from index pairs
  const adj = new Map<number, Set<number>>();
  for (let i = 0; i + 1 < line.indices.length; i += 2) {
    const a = line.indices[i];
    const b = line.indices[i + 1];
    if (a === b) continue;
    (adj.get(a) ?? adj.set(a, new Set()).get(a)!).add(b);
    (adj.get(b) ?? adj.set(b, new Set()).get(b)!).add(a);
  }
  const visitedEdge = new Set<string>();
  const ek = (a: number, b: number): string =>
    a < b ? `${a}_${b}` : `${b}_${a}`;
  const polylines: XYZ[][] = [];

  // Walk from endpoints (degree 1) first, then any remaining cycles.
  const starts = [...adj.keys()].filter((n) => (adj.get(n)?.size ?? 0) === 1);
  const seeds = starts.length > 0 ? starts : [...adj.keys()];

  for (const seed of seeds) {
    let cur = seed;
    const path: number[] = [];
    while (cur !== undefined) {
      path.push(cur);
      const nbrs = adj.get(cur);
      if (!nbrs) break;
      let nextN: number | undefined;
      for (const n of nbrs) {
        if (!visitedEdge.has(ek(cur, n))) {
          nextN = n;
          break;
        }
      }
      if (nextN === undefined) break;
      visitedEdge.add(ek(cur, nextN));
      cur = nextN;
    }
    if (path.length >= 2)
      polylines.push(path.map((idx) => pts[idx]).filter(Boolean) as XYZ[]);
  }
  return polylines.filter((p) => p.length >= 2);
}

/** Line graphics → LINESTRING / MULTILINESTRING. */
function linesToGeometry(
  lines: LineOut[],
  geo: GeoTransformer,
): FeatureGeometry | null {
  const parts: string[] = [];
  for (const line of lines) {
    for (const poly of chainPolylines(line)) {
      const wgs = geo.transformPoints(poly);
      if (!wgs || wgs.length < 2) continue;
      // de-dupe consecutive identical points
      const dedup = wgs.filter(
        (p, i) =>
          i === 0 || p.lon !== wgs[i - 1].lon || p.lat !== wgs[i - 1].lat,
      );
      if (dedup.length >= 2) parts.push(`(${ring(dedup)})`);
    }
  }
  if (parts.length === 0) return null;
  if (parts.length === 1)
    return { type: "LINE", wkt: `LINESTRING${parts[0]}`, source: "lines" };
  return {
    type: "MULTILINE",
    wkt: `MULTILINESTRING(${parts.join(", ")})`,
    source: "lines",
  };
}

/**
 * Build one FeatureGeometry per element id for the given mode.
 * Returns a map elementId(hex) → FeatureGeometry|null.
 */
export function buildGeometries(
  db: IModelDb,
  ids: string[],
  mode: GeometryMode,
  chordTol: number,
  geo: GeoTransformer,
): Map<string, FeatureGeometry | null> {
  const out = new Map<string, FeatureGeometry | null>();
  if (mode === "none") {
    for (const id of ids) out.set(normalizeId(id), null);
    return out;
  }

  // POINT mode — placement origin only (no faceting).
  if (mode === "point") {
    for (const id of ids) {
      const pl = readPlacement(db, id);
      out.set(normalizeId(id), pointFromOrigin(pl, geo));
    }
    return out;
  }

  // 2D-FOOTPRINT mode — line graphics first, then bbox rectangle, then origin point.
  const elements = extractGeometry(db, ids, chordTol);
  const linesById = new Map<string, LineOut[]>();
  for (const el of elements) {
    if (el.lines.count > 0)
      linesById.set(normalizeId(el.elementId), el.lines.segments);
  }

  for (const id of ids) {
    const key = normalizeId(id);
    const lines = linesById.get(key);
    let geom: FeatureGeometry | null = lines
      ? linesToGeometry(lines, geo)
      : null;
    if (!geom) {
      const pl = readPlacement(db, id);
      geom = polygonFromBBox(pl, geo) ?? pointFromOrigin(pl, geo);
    }
    out.set(key, geom);
  }
  return out;
}
