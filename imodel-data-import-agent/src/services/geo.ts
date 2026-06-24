/*---------------------------------------------------------------------------------------------
 * Geolocation — synchronous iModel spatial XYZ → WGS84 [lon°, lat°, elev m].
 *
 * Ported from the proven imodel-geometry-sidecar/coord-transformer.js. Uses the ECEF path,
 * which is synchronous and reliable over cloud checkpoints:
 *   1. iModel.ecefLocation.getTransform()  — spatial → ECEF (matrix multiply)
 *   2. Cartographic.fromEcef(ecef)         — ECEF → WGS84 (radians → degrees)
 *
 * getGeoCoordinatesFromIModelCoordinates is async/RPC and unreliable for batch use, and
 * spatialToCartographic does not exist on IModelDb. ECEF is the correct in-process route.
 *--------------------------------------------------------------------------------------------*/
import type { IModelDb } from "@itwin/core-backend";
import { Cartographic } from "@itwin/core-common";
import { Point3d, Transform } from "@itwin/core-geometry";

const RAD_TO_DEG = 180 / Math.PI;

export type Wgs84Point = { lon: number; lat: number; elev: number };

const roundTo = (val: number, decimals: number): number => {
  const f = 10 ** decimals;
  return Math.round(val * f) / f;
};

/** Geolocates iModel spatial coordinates to WGS84 using the iModel's ECEF location. */
export class GeoTransformer {
  private readonly ecefTransform: Transform | undefined;
  readonly hasGcs: boolean;

  constructor(iModel: IModelDb) {
    this.hasGcs = !!iModel.geographicCoordinateSystem;
    this.ecefTransform = iModel.ecefLocation
      ? iModel.ecefLocation.getTransform()
      : undefined;
    if (!this.ecefTransform) {
      console.error(
        "[geo] No EcefLocation on this iModel — coordinates are returned as raw spatial XYZ.",
      );
    }
  }

  /** Transform [x,y,z] triples to WGS84. Returns null if ANY point fails (avoids partial rings). */
  transformPoints(
    points: Array<[number, number, number]>,
  ): Wgs84Point[] | null {
    if (points.length === 0) return [];

    if (!this.ecefTransform) {
      // No GCS — pass through raw spatial coords (caller may load in project CRS instead).
      return points.map(([x, y, z]) => ({ lon: x, lat: y, elev: z ?? 0 }));
    }

    if (points.some(([x, y]) => !Number.isFinite(x) || !Number.isFinite(y))) {
      console.error("[geo] Input contains non-finite coordinates — skipped");
      return null;
    }

    const out: Wgs84Point[] = [];
    for (const [x, y, z] of points) {
      const ecef = this.ecefTransform.multiplyPoint3d(
        Point3d.create(x, y, z ?? 0),
      );
      const carto = Cartographic.fromEcef(ecef);
      if (!carto) return null;

      const lon = roundTo(carto.longitude * RAD_TO_DEG, 8);
      const lat = roundTo(carto.latitude * RAD_TO_DEG, 8);
      const elev = roundTo(carto.height ?? 0, 4);
      if (!Number.isFinite(lon) || !Number.isFinite(lat)) return null;
      out.push({ lon, lat, elev });
    }
    return out;
  }

  /** Convenience: transform a single point. */
  transformPoint(x: number, y: number, z = 0): Wgs84Point | null {
    const r = this.transformPoints([[x, y, z]]);
    return r && r.length > 0 ? r[0] : null;
  }
}
