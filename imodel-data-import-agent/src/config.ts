/*---------------------------------------------------------------------------------------------
 * Configuration loader for the iModel Data Import Service (Node agent).
 *
 * This configuration is fully SELF-CONTAINED — it has NO dependency on the .NET console app's
 * settings. Two sources, in priority order:
 *   1. Environment variables — the deployment path. The Job Framework / k8s inject credentials,
 *      so the container needs NO settings file:
 *        CLIENT_ID, CLIENT_SECRET, AUTHORITY, API_BASE_URL, ITWIN_ENV
 *   2. This package's OWN appsettings(.Development).json (next to package.json) — the local-dev
 *      convenience. It holds ONLY environment credentials/endpoints.
 *
 * iTwin / iModel / changeset ids are NOT stored here — they always arrive from the Job
 * Framework client via the JobSpec (or ITWIN_ID / IMODEL_ID / CHANGESET_ID env vars for the
 * local CLI / HTTP service). Env vars always win over the file.
 *--------------------------------------------------------------------------------------------*/
import * as fs from "fs";
import * as path from "path";

interface EnvSettings {
  Authority: string;
  ApiBaseUrl: string;
  ClientId: string;
  ClientSecret: string;
  Scopes: string[];
}

interface AppSettings {
  Environments: Record<string, EnvSettings>;
}

// This package's OWN root (lib/config.js -> ..). NOT the .NET console app's folder — the Node
// agent's configuration is deliberately self-contained.
const packageRoot = path.join(__dirname, "..");

/** Load this package's appsettings if present; undefined when container-only (env-driven). */
function tryLoadAppSettings(): AppSettings | undefined {
  const candidates = [
    path.join(packageRoot, "appsettings.Development.json"),
    path.join(packageRoot, "appsettings.json"),
  ];
  for (const file of candidates) {
    if (fs.existsSync(file))
      return JSON.parse(fs.readFileSync(file, "utf-8")) as AppSettings;
  }
  return undefined;
}

const env = (process.env.ITWIN_ENV ?? "qa").toLowerCase();
const settings = tryLoadAppSettings();
const fileEnv = settings?.Environments?.[env];

// Merge: env var → appsettings → throw if a required credential is missing from both.
const required = (
  envVar: string,
  fromFile: string | undefined,
  name: string,
): string => {
  const v = process.env[envVar] ?? fromFile;
  if (!v) {
    throw new Error(
      `Missing configuration '${name}'. Set ${envVar} (container) or provide ` +
        `appsettings(.Development).json with Environments.${env}.${name} (local).`,
    );
  }
  return v;
};

const authority = required("AUTHORITY", fileEnv?.Authority, "Authority");
const apiBaseUrl = required("API_BASE_URL", fileEnv?.ApiBaseUrl, "ApiBaseUrl");
const clientId = required("CLIENT_ID", fileEnv?.ClientId, "ClientId");
const clientSecret = required(
  "CLIENT_SECRET",
  fileEnv?.ClientSecret,
  "ClientSecret",
);

// iTwin.js targets the production API by default. For QA/DEV we must set the URL prefix
// (qa- / dev-) BEFORE IModelHost.startup so the iModels + IMS clients hit the right host.
const urlPrefix = env === "qa" ? "qa-" : env === "dev" ? "dev-" : "";
if (urlPrefix) process.env.IMJS_URL_PREFIX = urlPrefix;

export const config = {
  env,
  urlPrefix,
  clientId,
  clientSecret,
  authority,
  // Base URL of the iTwin Platform API for this environment (e.g. https://qa-api.bentley.com).
  // The iModels client must be pointed here explicitly — it does NOT read IMJS_URL_PREFIX,
  // it defaults to production (https://api.bentley.com). Sending a QA token to prod => 401.
  apiBaseUrl,
  // The unified platform scope covers imodels:read used for briefcase download.
  scope: "itwin-platform",
  // Target ids come from the Job Framework client via the JobSpec (or ITWIN_ID / IMODEL_ID /
  // CHANGESET_ID env vars for the local CLI / HTTP service). They are deliberately NOT read
  // from this package's settings file.
  iTwinId: process.env.ITWIN_ID ?? "",
  iModelId: process.env.IMODEL_ID ?? "",
  changesetId: process.env.CHANGESET_ID ?? "",
};

export type Config = typeof config;
