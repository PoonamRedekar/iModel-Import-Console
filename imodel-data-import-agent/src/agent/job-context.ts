/*---------------------------------------------------------------------------------------------
 * Job context resolution.
 *
 * The Job Framework starts the agent container and injects parameters. We accept the JobSpec
 * from (in priority order):
 *   1. JOB_SPEC_FILE  — path to a JSON file containing the full JobSpec (preferred for k8s;
 *                       the .NET client writes it / mounts it as a ConfigMap or secret).
 *   2. JOB_SPEC       — the full JobSpec as an inline JSON string (small specs).
 *   3. Individual env vars + CLI flags — convenient for local runs / smoke tests.
 *
 * Anything not provided falls back to the repo appsettings Defaults (via ./config), so a bare
 * `node lib/agent/imodel-import-agent.js --class Deck__x005C__Deck` works against the default
 * iModel for local testing.
 *--------------------------------------------------------------------------------------------*/
import * as fs from "fs";

import { config } from "../config";
import type { ClassSpec, GeometryMode, JobSpec } from "./contracts";

function parseGeometryMode(raw: string | undefined): GeometryMode {
  const v = (raw ?? "").trim().toLowerCase();
  if (
    v === "2d-footprint" ||
    v === "2dfootprint" ||
    v === "footprint" ||
    v === "2d"
  )
    return "2d-footprint";
  if (v === "none" || v === "off") return "none";
  return "point";
}

/** Minimal CLI parser (key/value flags). Used only for local runs. */
function parseCli(argv: string[]): Record<string, string> {
  const out: Record<string, string> = {};
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (!a.startsWith("--")) continue;
    const key = a.slice(2);
    const next = argv[i + 1];
    if (next && !next.startsWith("--")) {
      out[key] = next;
      i++;
    } else {
      out[key] = "true";
    }
  }
  return out;
}

function loadSpecFromFileOrEnv(): JobSpec | undefined {
  const specFile = process.env.JOB_SPEC_FILE;
  if (specFile && fs.existsSync(specFile)) {
    return JSON.parse(fs.readFileSync(specFile, "utf-8")) as JobSpec;
  }
  const inline = process.env.JOB_SPEC;
  if (inline) {
    return JSON.parse(inline) as JobSpec;
  }
  return undefined;
}

/** Build a JobSpec from individual env vars + CLI flags (local / smoke-test path). */
function assembleSpec(argv: string[]): JobSpec {
  const cli = parseCli(argv);
  const env = process.env;

  const get = (
    envKey: string,
    cliKey: string,
    fallback?: string,
  ): string | undefined => env[envKey] ?? cli[cliKey] ?? fallback;

  const classNames = (get("JOB_CLASSES", "class") ?? "")
    .split(",")
    .map((s) => s.trim())
    .filter(Boolean);

  const classes: ClassSpec[] = classNames.map((className) => ({
    className,
    schema: get("JOB_SCHEMA", "schema") ?? "",
    // No property list in the lite path → agent retrieves all available properties.
    properties: [],
    aspectClasses: [],
  }));

  return {
    jobId: get("JOB_ID", "job-id") ?? `local-${Date.now()}`,
    iTwinId: get("ITWIN_ID", "itwin", config.iTwinId)!,
    iModelId: get("IMODEL_ID", "imodel", config.iModelId)!,
    changesetId: get("CHANGESET_ID", "changeset", config.changesetId) ?? "",
    environment: get("ITWIN_ENV", "env", config.env)!,
    geometryMode: parseGeometryMode(get("GEOMETRY_MODE", "geometry-mode")),
    pageSize: Number(get("PAGE_SIZE", "page-size", "200")),
    chordTolerance: Number(get("CHORD_TOL", "tol", "0.01")),
    dimesStagingUrl: get(
      "DIMES_STAGING_URL",
      "dimes-url",
      "http://localhost:5080",
    )!,
    jobStatusUrl: get("JOB_STATUS_URL", "status-url"),
    classes,
  };
}

/** Resolve the JobSpec the agent should execute. */
export function resolveJobSpec(
  argv: string[] = process.argv.slice(2),
): JobSpec {
  const fromFile = loadSpecFromFileOrEnv();
  const spec = fromFile ?? assembleSpec(argv);

  // Normalize / validate.
  spec.geometryMode = parseGeometryMode(spec.geometryMode);
  spec.pageSize = spec.pageSize && spec.pageSize > 0 ? spec.pageSize : 200;
  spec.chordTolerance =
    spec.chordTolerance && spec.chordTolerance > 0 ? spec.chordTolerance : 0.01;
  if (!spec.classes || spec.classes.length === 0) {
    throw new Error(
      "JobSpec has no classes to import. Provide JOB_SPEC(_FILE), or --class <name> for local runs.",
    );
  }
  if (!spec.dimesStagingUrl) {
    throw new Error(
      "JobSpec.dimesStagingUrl is required — the agent has no direct DB access.",
    );
  }
  return spec;
}
