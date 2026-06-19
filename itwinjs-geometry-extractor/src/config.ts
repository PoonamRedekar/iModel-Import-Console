/*---------------------------------------------------------------------------------------------
 * Configuration loader.
 *
 * Reuses the SAME credentials and IDs as the .NET console app by reading the existing
 * appsettings.Development.json (one folder up). No secrets are duplicated here.
 *
 * Override the environment with:  set ITWIN_ENV=qa   (or dev)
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
  Defaults: { ITwinId: string; IModelId: string; ChangesetId: string };
}

// itwinjs-geometry-extractor/lib/config.js  ->  ../../  ->  iModel-Import-Console/
const repoRoot = path.join(__dirname, "..", "..");

function loadAppSettings(): AppSettings {
  // Prefer Development (has real secrets), fall back to base appsettings.json
  const candidates = [
    path.join(repoRoot, "appsettings.Development.json"),
    path.join(repoRoot, "appsettings.json"),
  ];
  for (const file of candidates) {
    if (fs.existsSync(file))
      return JSON.parse(fs.readFileSync(file, "utf-8")) as AppSettings;
  }
  throw new Error(
    `Could not find appsettings(.Development).json in ${repoRoot}. ` +
      `Run from the itwinjs-geometry-extractor folder inside the .NET project.`,
  );
}

const env = (process.env.ITWIN_ENV ?? "qa").toLowerCase();
const settings = loadAppSettings();
const envCfg = settings.Environments[env];
if (!envCfg) throw new Error(`Environment '${env}' not found in appsettings.`);

// iTwin.js targets the production API by default. For QA/DEV we must set the URL prefix
// (qa- / dev-) BEFORE IModelHost.startup so the iModels + IMS clients hit the right host.
const urlPrefix = env === "qa" ? "qa-" : env === "dev" ? "dev-" : "";
if (urlPrefix) process.env.IMJS_URL_PREFIX = urlPrefix;

export const config = {
  env,
  urlPrefix,
  clientId: envCfg.ClientId,
  clientSecret: envCfg.ClientSecret,
  authority: envCfg.Authority,
  // Base URL of the iTwin Platform API for this environment (e.g. https://qa-api.bentley.com).
  // The iModels client must be pointed here explicitly — it does NOT read IMJS_URL_PREFIX,
  // it defaults to production (https://api.bentley.com). Sending a QA token to prod => 401.
  apiBaseUrl: envCfg.ApiBaseUrl,
  // The unified platform scope covers imodels:read used for briefcase download.
  scope: "itwin-platform",
  iTwinId: settings.Defaults.ITwinId,
  iModelId: settings.Defaults.IModelId,
  changesetId: settings.Defaults.ChangesetId,
};

export type Config = typeof config;
