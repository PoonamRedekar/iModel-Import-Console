/*---------------------------------------------------------------------------------------------
 * Data contracts shared across the iModel Data Import Service.
 *
 * These mirror the C# types in Services/JobFramework/JobModels.cs and MUST stay in sync.
 * They are the seams between:
 *   .NET client  ──JobSpec──▶  Job Framework  ──▶  Node agent
 *   Node agent   ──StagingBatch──▶  DImES Staging API
 *   Node agent   ──JobProgress──▶  Job Framework status store
 *--------------------------------------------------------------------------------------------*/

/** How geometry should be produced for a feature. */
export type GeometryMode = "point" | "2d-footprint" | "none";

/** One mapped ECClass the agent must import, plus the properties to retrieve.
 *  The .NET client supplies a FLAT list of mapped source property names (read straight from
 *  Core DB). The AGENT splits them into element-level vs aspect-level using iModel metadata
 *  (the migrated STEP 1b logic) — so the client needs no iModel/RPC access. */
export interface ClassSpec {
  /** Core DB segment leaf class name, e.g. "Deck__x005C__Deck". */
  className: string;
  /** Schema the class lives in, e.g. "CivilDesignerProductsDynamic". "" = auto-resolve. */
  schema?: string;
  /** Flat list of mapped source property names. Empty = retrieve all available properties. */
  properties?: string[];
  /** Optional allow-list of fully-qualified aspect classes ("Schema:Class"). Empty = all. */
  aspectClasses?: string[];
}

/** Everything the Node agent needs to run an import. Produced by the .NET client. */
export interface JobSpec {
  jobId: string;
  iTwinId: string;
  iModelId: string;
  /** "" = latest changeset (resolved by the agent). */
  changesetId: string;
  /** "qa" | "dev" | "prod" — selects API host + URL prefix. */
  environment: string;
  geometryMode: GeometryMode;
  /** Elements processed per batch posted to DImES. */
  pageSize: number;
  /** Chord tolerance (metres) for B-Rep faceting in 2d-footprint mode. */
  chordTolerance: number;
  /** Base URL of the DImES staging API the agent pushes batches to. */
  dimesStagingUrl: string;
  /** Optional base URL for Job Framework status callbacks. */
  jobStatusUrl?: string;
  classes: ClassSpec[];
}

/** Processed, geolocated geometry for one feature (WGS84 / EPSG:4326). */
export interface FeatureGeometry {
  /** ARS-compatible geometry kind. */
  type: "POINT" | "LINE" | "MULTILINE" | "POLYGON";
  /** Well-Known Text in EPSG:4326. */
  wkt: string;
  /** Provenance: geom | brep+geom | brep→bbox | point→origin | lines | mesh-hull. */
  source: string;
}

/** One element's extracted, pre-mapping data. DImES applies mapping to this. */
export interface FeatureRecord {
  elementId: string;
  classFullName: string;
  userLabel: string | null;
  /** Element-level source property values (raw, keyed by source property name). */
  properties: Record<string, string | null>;
  /** Aspect-level source property values (raw, keyed by source property name). */
  aspectProperties: Record<string, string | null>;
  /** Processed geometry (already WGS84 WKT), or null when none/unavailable. */
  geometry: FeatureGeometry | null;
}

/** A page of features for ONE class, posted to the DImES staging API. */
export interface StagingBatch {
  jobId: string;
  iTwinId: string;
  iModelId: string;
  changesetId: string;
  className: string;
  page: { index: number; size: number; isLast: boolean };
  features: FeatureRecord[];
}

/** DImES response to a posted batch. */
export interface StagingBatchResult {
  received: number;
  staged: number;
  geometriesStaged: number;
  skipped: number;
  errors?: string[];
}

export type JobState = "running" | "succeeded" | "failed";

/** Progress / completion event reported to the Job Framework status store. */
export interface JobProgress {
  jobId: string;
  state: JobState;
  className?: string;
  processed: number;
  total: number;
  page?: number;
  message?: string;
  error?: string;
}
