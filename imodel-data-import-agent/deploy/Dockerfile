# ─────────────────────────────────────────────────────────────────────────────
# iModel Data Import Agent — container image
#
# Build context: the imodel-data-import-agent folder. The container is fully env-driven (see
# src/config.ts) — it does NOT need the .NET appsettings file. Credentials + ids arrive as
# environment variables / the injected JobSpec from the Job Framework.
#
#   docker build -f deploy/Dockerfile -t imodel-data-import-agent:latest .
# ─────────────────────────────────────────────────────────────────────────────

# ── Build stage: compile TypeScript, install native iTwin.js addons ──────────
FROM node:20-bookworm AS build
WORKDIR /app

# Native addon (@bentley/imodeljs-native) ships prebuilt, but keep toolchain available
# in case a transitive dep needs to compile.
RUN apt-get update && apt-get install -y --no-install-recommends \
  python3 make g++ ca-certificates \
  && rm -rf /var/lib/apt/lists/*

COPY package.json package-lock.json ./
# @bentley/imodeljs-native (the native addon) is hosted on Bentley's private Azure Artifacts
# feed. Authenticate npm ci with the .npmrc passed as a BuildKit secret - mounted ONLY for this
# step, so the token is NEVER baked into an image layer. Pass it with:
#   docker build --secret id=npmrc,src=$HOME/.npmrc ...
RUN --mount=type=secret,id=npmrc,target=/root/.npmrc npm ci

COPY tsconfig.json ./
COPY src ./src
RUN npm run build

# Drop dev dependencies for a lean runtime node_modules.
RUN npm prune --omit=dev

# ── Runtime stage ────────────────────────────────────────────────────────────
FROM node:20-bookworm-slim AS runtime
ENV NODE_ENV=production
WORKDIR /app

# The iTwin.js cloud checkpoint (BeSQLite cloud cache, libcurl-based) negotiates TLS with Azure
# blob storage to stream blocks. The slim runtime omits ca-certificates, which surfaced as
# "Cloud cache connect failed: ... Problem with the SSL CA cert". Install the CA bundle and pin
# the standard paths so the native addon's TLS stack can find them.
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates \
  && rm -rf /var/lib/apt/lists/*
ENV SSL_CERT_FILE=/etc/ssl/certs/ca-certificates.crt
ENV SSL_CERT_DIR=/etc/ssl/certs

# Non-root user.
RUN groupadd -r app && useradd -r -g app app

# iTwin.js needs a writable cache dir for streamed checkpoint blocks.
ENV ITWIN_CACHE_DIR=/cache
RUN mkdir -p /cache && chown -R app:app /cache

COPY --from=build /app/node_modules ./node_modules
COPY --from=build /app/lib ./lib
COPY --from=build /app/package.json ./package.json

USER app

# The Job Framework injects the JobSpec via JOB_SPEC_FILE / JOB_SPEC and credentials via env.
ENTRYPOINT ["node", "lib/agent/imodel-import-agent.js"]
