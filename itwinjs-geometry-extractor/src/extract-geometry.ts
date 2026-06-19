/*---------------------------------------------------------------------------------------------
 * Complete geometry extractor — CLI.
 *
 * Thin command-line wrapper over ./extractor. Opens a read-only checkpoint, facets the
 * requested elements with the iTwin.js native kernel, and prints the COMPLETE geometry as a
 * single JSON document to stdout. (For an always-on HTTP service that the .NET app calls, see
 * ./server.ts — both share the exact same extraction core in ./extractor.ts.)
 *
 * OUTPUT (stdout — no files written; diagnostics go to stderr)
 *   { count, chordTolerance, elements: [ ElementGeometry, … ] }
 *     - metadata (class, label, category, placement)
 *     - geometryStreamSummary (primitive types present in the stream)
 *     - meshes: facetted Polyfaces in iModel-JSON (point[] + pointIndex[]) = the real shape
 *     - lines / partReferences (sheet/wire bodies and shared GeometryPart references)
 *
 * USAGE (from this folder)
 *   npm install
 *   npm run build
 *   node lib/extract-geometry.js --ids "0x2000000032b,0x2000000046a"
 *   node lib/extract-geometry.js --class "CivilDesignerProductsDynamic:Deck__x005C__Deck" --limit 12
 *   node lib/extract-geometry.js --limit 50              # any GeometricElement3d
 *   node lib/extract-geometry.js --ids 0x... --tol 0.005 # finer mesh (chord tolerance, metres)
 *   node lib/extract-geometry.js --ids 0x... --verbose   # native kernel / checkpoint trace
 *--------------------------------------------------------------------------------------------*/
import {
  extractGeometry,
  openCheckpoint,
  resolveElementIds,
  shutdownHost,
  startupHost,
} from "./extractor";
import { config } from "./config";

// ─────────────────────────────────────────────────────────────────────────────
// CLI parsing
// ─────────────────────────────────────────────────────────────────────────────
interface CliArgs {
  ids: string[];
  className?: string;
  limit: number;
  tol: number;
  verbose: boolean;
}

function parseArgs(): CliArgs {
  const argv = process.argv.slice(2);
  const out: CliArgs = { ids: [], limit: 1000, tol: 0.01, verbose: false };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    const next = argv[i + 1];
    switch (a) {
      case "--ids":
        out.ids = (next ?? "")
          .split(",")
          .map((s) => s.trim())
          .filter(Boolean);
        i++;
        break;
      case "--class":
        out.className = next;
        i++;
        break;
      case "--limit":
        out.limit = Number(next) || out.limit;
        i++;
        break;
      case "--tol":
        out.tol = Number(next) || out.tol;
        i++;
        break;
      case "--verbose":
        out.verbose = true;
        break;
      default:
        break;
    }
  }
  return out;
}

// ─────────────────────────────────────────────────────────────────────────────
// Main
// ─────────────────────────────────────────────────────────────────────────────
async function main(): Promise<void> {
  const args = parseArgs();

  // Diagnostics → stderr so STDOUT carries ONLY the JSON payload (capture/pipe friendly).
  console.error("──────────────────────────────────────────────────────────");
  console.error("  iTwin.js Complete Geometry Extractor (CLI)");
  console.error("──────────────────────────────────────────────────────────");
  console.error(
    `  Environment : ${config.env}  (prefix '${config.urlPrefix}')`,
  );
  console.error(`  iTwinId     : ${config.iTwinId}`);
  console.error(`  iModelId    : ${config.iModelId}`);
  console.error(`  Changeset   : ${config.changesetId}`);
  console.error(`  Chord tol   : ${args.tol} m`);
  console.error();

  await startupHost(args.verbose);
  try {
    console.error(
      "[INFO] Authenticated. Opening read-only checkpoint (no briefcase lease)…",
    );
    const db = await openCheckpoint();
    console.error(`[INFO] Checkpoint opened (changeset ${db.changeset.id}).`);

    const ids = await resolveElementIds(db, {
      ids: args.ids,
      className: args.className,
      limit: args.limit,
    });
    console.error(`[INFO] ${ids.length} element(s) to extract.`);
    if (ids.length === 0) {
      console.error("[WARN] No elements matched. Provide --ids or --class.");
      process.stdout.write(
        JSON.stringify({ count: 0, chordTolerance: args.tol, elements: [] }),
      );
      return;
    }

    // Facet everything with the native kernel (B-Reps tessellated here).
    const elements = extractGeometry(db, ids, args.tol);

    // Return the COMPLETE geometry as a single JSON document on stdout — no files written.
    process.stdout.write(
      JSON.stringify({
        count: elements.length,
        chordTolerance: args.tol,
        elements,
      }),
    );

    // Human-readable per-element summary → stderr.
    let withMesh = 0;
    for (const el of elements) {
      if (el.meshes.count > 0) withMesh++;
      console.error(
        `  ✓ ${el.elementId}  meshes=${el.meshes.count} ` +
          `(pts=${el.meshes.totalPoints}, tris=${el.meshes.totalTriangles})  ` +
          `lines=${el.lines.count} (${el.lines.totalSegments}seg)  ` +
          `parts=${el.partReferences.length}  ` +
          `stream=[${el.geometryStreamSummary.entryTypes.join(",")}]`,
      );
    }
    console.error("──────────────────────────────────────────────────────────");
    console.error(`  Elements returned  : ${elements.length}`);
    console.error(`  With real mesh     : ${withMesh}`);
    console.error("──────────────────────────────────────────────────────────");
  } finally {
    await shutdownHost();
  }
}

main().catch((err) => {
  console.error("[FATAL]", err);
  process.exitCode = 1;
});
