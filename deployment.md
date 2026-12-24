# TournamentAssistant deployment and release build

The release builder produces the server container, TypeScript client, TournamentAssistantUI web/desktop packages, Quest QMOD, and the complete PCVR compatibility matrix.

## One port for everything

The server serves **everything on a single port** (`TA_PORT`, default `8675` inside the container) over plain **http/ws**:

| Path                   | Purpose                                                        |
| ---------------------- | -------------------------------------------------------------- |
| `/`                    | Game clients, website and replay publishers (binary WebSocket) |
| `/live/u/{platformId}` | Live replay stream viewers (WebSocket)                         |
| `/live/stats`          | Live stats viewers (WebSocket)                                 |
| `/api/...`             | REST API and file server (images, sabers, replays)            |
| `/swagger`             | API explorer                                                   |
| `/bks`                 | BeatKhana REST routes                                          |
| `/oauth`               | Discord OAuth callback                                         |

A reverse proxy terminates TLS and upgrades `http`→`https` / `ws`→`wss`. In front of the proxy the public port is normally `443`. There is no raw-TLS TCP port and no separate websocket/API/OAuth ports anymore — one port, one process, one `compose.yml`.

Alternatively the server can terminate TLS itself (`TA_USE_TLS=true` with a PFX), but reverse-proxy mode is recommended.

## Configuration lives in `.env`

All configuration comes from environment variables, loaded from `.env` next to `compose.yml`. Copy [`.env.example`](.env.example) to `.env` and fill it in; the build script also writes the deployment-specific keys for you (preserving any secrets already present). There is no `serverConfig.json` to edit — a legacy one is still read if present, but env always wins.

The important keys:

```ini
TA_PORT=8675                 # the one port inside the container
TA_BIND=127.0.0.1            # 127.0.0.1 behind a proxy, 0.0.0.0 to expose directly
TA_SERVER_ADDRESS=server.ta.example.com   # hostname clients reach through the proxy
TA_PUBLIC_PORT=443           # port advertised to clients / written into tournament records
TA_PUBLIC_BASE_URL=https://server.ta.example.com   # used for file links and the OAuth redirect
TA_USE_TLS=false             # true only when terminating TLS in-process

TA_JWT_PRIVATE_KEY=          # RSA private key the server signs its tokens with (never expires)
TA_BEATKHANA_PUBLIC_KEY=     # BeatKhana's public key, used to verify sign-in tokens (not secret)

# Optional
TA_DISCORD_CLIENT_ID=
TA_DISCORD_CLIENT_SECRET=
TA_BOT_TOKEN=
TA_S3_ENDPOINT=https://api.s3.beatkhana.com
TA_S3_BUCKET=tournamentassistant
TA_S3_REGION=us-east-1
TA_S3_ACCESS_KEY=
TA_S3_SECRET_KEY=
TA_DOWNLOADS_UPLOAD_KEY=     # the key the build pipeline uploads downloads with, see Downloads below
```

### Keys do not expire

The server signs the tokens it issues (websocket, REST and bot tokens) with a **non-expiring RSA key**, validated as an `RsaSecurityKey` rather than an X509 certificate — so there are no certificate expiry dates in the auth path and tokens never stop validating because a cert aged out.

- `TA_JWT_PRIVATE_KEY` — the signing key, as a PKCS#8 PEM (single line, `\n` between PEM lines). Leave it unset and the server generates and persists `files/jwt-private.pem` on first start. Generate one explicitly with:
  ```bash
  openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out jwt-private.pem
  ```
- `TA_BEATKHANA_PUBLIC_KEY` — BeatKhana's SPKI public-key PEM, used to verify BeatKhana sign-in tokens (Quest standalone). Public, not a secret. Falls back to `files/beatkhana-public.pem`.
- `TA_PLUGIN_PUBLIC_KEY` / `TA_MOCK_PUBLIC_KEY` — optional; only to verify legacy player and mock-client tokens. When unset the server falls back to the public half of `files/player.pfx` / `files/mock.pfx` if present.

TLS certificates are only needed when `TA_USE_TLS=true` (direct mode); behind a proxy the proxy holds the certificate.

## Build prerequisites

All platforms need Git, PowerShell 7 (`pwsh`), OpenSSL, Docker with Compose v2, Node.js/npm, `protoc`, Rust/Cargo for TournamentAssistantUI, QPM-RS and the Android NDK/toolchain for Quest, plus the .NET SDK and Beat Saber reference assemblies for PCVR. PCVR and Quest compilation normally run on the Windows machine with the supported Beat Saber installs / the Quest toolchain.

Ubuntu/Debian host tools:

```bash
sudo apt-get update
sudo apt-get install -y git openssl protobuf-compiler ca-certificates curl
docker --version && docker compose version && pwsh --version && node --version && protoc --version
```

Initialize a new clone with submodules (`TournamentAssistantClient`, `TournamentAssistantProtos`):

```bash
git clone --recurse-submodules https://github.com/MatrikMoon/TournamentAssistant
cd TournamentAssistant
git submodule update --init --recursive
```

## Release build

From the repository root:

```bash
pwsh ./scripts/build-deployment.ps1
```

The script asks for the public TA server URL (e.g. `https://server.ta.example.com`), the release version, the deployment mode (proxy or direct TLS), and whether to generate/import/keep certificates (only relevant for direct TLS).

It then:

- stamps the server address, **single public port** and version into Shared (`Constants.cs`), the Server, PCVR metadata, Quest (`Constants.hpp`), protobuf tooling, and the TypeScript client;
- generates the TypeScript protobuf files and builds `TournamentAssistantClient`;
- builds TournamentAssistantUI as static web output and native Tauri bundles;
- builds and packages the standalone `.qmod`;
- builds all supported PCVR targets without switching branches;
- updates `.env` with the deployment keys (`TA_PORT`, `TA_BIND`, `TA_SERVER_ADDRESS`, `TA_PUBLIC_PORT`, `TA_PUBLIC_BASE_URL`, `TA_USE_TLS`), **preserving existing secrets**;
- builds the server Docker image using [compose.yml](compose.yml).

Artifacts land under `Artifacts/<version>/` (`TournamentAssistantClient/`, `TournamentAssistantUI/Web/`, `TournamentAssistantUI/Desktop/`, `TournamentAssistant-Standalone-<version>.qmod`, `PCVR/`).

Useful switches:

```text
-Port N                Internal container port (default 8675)
-DeploymentMode        ReverseProxy (default) or DirectTls
-NoRestore             Do not run npm install/ci or qpm restore
-NoDockerBuild         Prepare/build clients without building the server image
-NativeServerPublish   Also create a native dotnet publish artifact
-SkipStandalone        Skip the Quest build
-SkipClient            Skip protobuf generation and the TypeScript client build
-SkipUi                Skip TournamentAssistantUI web and desktop builds
-SkipPcvr              Skip all PCVR builds
-SkipCertificates      Do not prompt for or validate certificates
-PcvrGameVersion VER   Build All or one supported Beat Saber version
-PcvrReferencesRoot    Root containing one reference directory per version
```

Fully non-interactive, reverse-proxy (the common case):

```bash
pwsh ./scripts/build-deployment.ps1 \
  -ServerUrl https://server.ta.example.com \
  -Version 1.6.0 \
  -DeploymentMode ReverseProxy \
  -SkipCertificates
```

Direct TLS with generated local certificates (development):

```bash
pwsh ./scripts/build-deployment.ps1 \
  -ServerUrl https://localhost \
  -Version 1.6.0 \
  -DeploymentMode DirectTls \
  -CertificateMode Generate
```

## PCVR builds

The supported targets are 1.29.1, 1.34.2, 1.39.1, 1.40.8, 1.41.1, and 1.42.0. The builder uses the current commit for every target. Pass `-SourceBranch` to build a different branch or commit.

On a clean Windows checkout, initialize the submodules and restore the plugin's NuGet packages from the repository root.

```powershell
git submodule update --init --recursive
msbuild TournamentAssistant/TournamentAssistant.csproj /t:Restore /p:RestorePackagesConfig=true "/p:RestoreRepositoryPath=$PWD\packages"
```

On the Windows build host, either arrange full game installs under `O:\BSManager\BSInstances\<version>\...`, or create a reference-only root with the same version subdirectories and pass `-ReferencesRoot`.

```powershell
pwsh ./build-all-versions.ps1 -SkipUi -GameVersion All -PluginVersion 1.6.0 -BeatSaberBaseDir 'O:\BSManager\BSInstances'
pwsh ./build-all-versions.ps1 -SkipUi -GameVersion 1.40.8 -PluginVersion 1.6.0 -ReferencesRoot ./Refs
```

With `-PluginVersion`, the builder stamps that version into the plugin and writes DLLs to `Artifacts/<plugin-version>/PCVR/` as `TournamentAssistant_<game-version>.dll`. Staged sources live under `.build/build-all-versions/<run>/<game-version>`; `-NoBuild` prepares sources without compiling, `-KeepStage` keeps them after a successful compile.

## Running the server

Copy `.env.example` to `.env` and fill it in (or let the build script write the deployment keys), then:

```bash
docker compose -f compose.yml config          # validate
docker compose -f compose.yml up -d
docker compose -f compose.yml ps
docker compose -f compose.yml logs -f tournament-assistant-server
```

First startup creates persistent SQLite state under `deployment/files` (mounted at `/app/files`): `TournamentDatabase.db`, `QualifierDatabase.db`, `UserDatabase.db`, the file index `FileDatabase.db`, `jwt-private.pem` (if generated), and `FileServerContent/` for local file storage. Never commit `deployment/files`; it holds keys, databases, uploaded files and credentials and is excluded by `.gitignore`.

Stop / start / restart without deleting data:

```bash
docker compose -f compose.yml stop
docker compose -f compose.yml start
docker compose -f compose.yml restart tournament-assistant-server
```

### Firewall

Behind a proxy, only the proxy's public port (443) needs to be open; the server binds to `127.0.0.1:${TA_PORT}`. In direct mode, open `TA_PUBLIC_PORT`.

## File storage (S3) and migrations

Uploaded images, shared custom sabers and replays are kept in an S3-compatible bucket (default: self-hosted SeaweedFS at `https://api.s3.beatkhana.com`, bucket `tournamentassistant`). Set `TA_S3_ACCESS_KEY` / `TA_S3_SECRET_KEY` to enable it; without keys, files stay on local disk under `files/FileServerContent`.

Objects are stored as `images/<guid>`, `sabers/<guid>.<saber|whacker|qsaber>` and `replays/<tournament>/<guid>.tarf`; where each file lives is indexed in `files/FileDatabase.db`.

Replays themselves follow the same pattern as tournaments and users: a SQLite metadata database, `files/ReplayDatabase.db`, holds one row per replay (who, what map, when, size, storage key), and the `.tarf` file lives in the bucket. There is no Postgres dependency at runtime. A one-time import from an old Postgres replay archive is available through `--migrate-replays` (below).

**Migrations are scripts, never a startup step.** A freshly configured server never touches the database or bucket on its own. Move existing content deliberately:

```powershell
# Move local files into the bucket
./scripts/migrate-files-to-s3.ps1

# One-time only: import an old Postgres replay archive into files/ReplayDatabase.db + the bucket.
# The Postgres URL is passed on the command line and is never read from .env.
./scripts/migrate-files-to-s3.ps1 -PostgresUrl "postgres://user:password@host:5432/database?sslmode=require"

# Point every tournament at the single public endpoint (run after the move to 443, then restart)
./scripts/set-tournament-server.ps1 -Address server.ta.example.com -Port 443
docker compose -f compose.yml restart tournament-assistant-server
```

Both scripts run the server's one-shot maintenance modes (`--migrate-files`, `--migrate-replays`, `--set-tournament-server`) in a throwaway container that shares the live `.env` and `deployment/files` volume.

## Downloads

The server hosts the files TA offers for download (the PC and Quest mods, developer tools and the UI), in four categories: `pc-mods`, `standalone-mods`, `developer-tools` and `ui`. They are stored in the bucket like everything else, under `downloads/<category>/<name>`.

```text
GET  /downloads                              every download, its latest version and its history, as JSON
GET  /downloads/<category>/<name>            the latest version
GET  /downloads/<category>/<name>/<id>       one specific version
POST /downloads/<category>                   upload a new version (multipart: file, and optionally name and version)
```

Uploading needs the `X-Upload-Key` header set to `TA_DOWNLOADS_UPLOAD_KEY`; without that setting uploads are refused. Any file type can be uploaded. A file is stored under its own name unless `name` is given. Uploading under a name that already exists makes the upload the latest version, and the previous one is renamed to `downloads/<category>/history/<name>-<version>-<time>.<ext>` and stays downloadable by its id. Uploading the same file and version as the latest changes nothing.

```bash
curl --fail -H "X-Upload-Key: $TA_DOWNLOADS_UPLOAD_KEY" \
  -F "file=@TournamentAssistant.dll" -F "version=1.6.0" \
  https://server.ta.example.com/downloads/pc-mods
```

Uploads can be up to 1 GB. Nginx accepts only 1 MB request bodies by default, so raise `client_max_body_size` on the proxy (for example `client_max_body_size 1g;`, or in Nginx Proxy Manager's advanced settings).

## Custom sabers from a URL

Shared sabers are named by their content (a guid made from the file's SHA-256), so the same saber is only stored once, and anyone can download one with `GET /api/sabers/<guid>`.

Replays reference the saber in their TARF header's custom fields. The raw reference is kept exactly as before so **every existing TARF decoder still reads it unchanged**:

- `sabers` — the guid (the raw reference)
- `sabers_url` — the ready-made download URL (added, optional)
- `sabers_endpoint` — the base the file is served from, so the file is at `{endpoint}{guid}` (added, optional)

A decoder that only knows `sabers` ignores the two added fields. During **live replay streaming** the whole reference travels in the `ReplayStreamStart` extension `ta:saber` (a JSON `{guid, fileName, url, endpoint}`), which the server caches and hands to any viewer, including one that joins mid-stream. On the PCVR plugin and the Quest standalone the saber is hashed and uploaded in the background as soon as TournamentAssistant is signed in, again when another saber is picked, and checked once more when a song loads (only when saber sharing is enabled), so the reference is ready long before gameplay starts. The question whether to share sabers is asked once, in the TournamentAssistant menu before it signs in.

## Reverse proxy

Behind a proxy, `TA_BIND=127.0.0.1` keeps the server loopback-only; the proxy terminates TLS and forwards **everything** to the one port with WebSocket upgrade enabled. A single location is enough:

```nginx
server {
    listen 443 ssl http2;
    server_name server.ta.example.com;

    ssl_certificate     /etc/letsencrypt/live/server.ta.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/server.ta.example.com/privkey.pem;

    location / {
        proxy_pass http://127.0.0.1:8675;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-Proto https;
    }
}
```

Public endpoints then become:

```text
wss://server.ta.example.com/                         (game clients, website)
wss://server.ta.example.com/live/u/PLATFORM_ID       (live replay viewers)
https://server.ta.example.com/api/file/FILE_ID
https://server.ta.example.com/api/sabers/GUID
https://server.ta.example.com/downloads
https://server.ta.example.com/swagger/index.html
```

With Nginx Proxy Manager, create one WebSocket-enabled proxy host forwarding `/` to `127.0.0.1:8675` with "Websockets Support" on — no per-path locations are needed.

Verify from another machine:

```bash
curl -I https://server.ta.example.com/swagger/index.html
websocat wss://server.ta.example.com/live/u/7651234561789123
```

The live WebSocket stays connected and silent until that platform ID publishes replay data.

## Direct TLS (no proxy)

Set `TA_USE_TLS=true` and provide a PFX (`TA_TLS_PFX_PATH`, `TA_TLS_PFX_PASSWORD`). Generate self-signed certificates for development with `-CertificateMode Generate`. Because the certificate is self-signed, clients must trust `deployment/files/server.crt`.

For a public certificate, obtain one with Certbot and export to PKCS#12 with the SHA1/3DES options (kept compatible with the server's .NET Core 3.1 runtime):

```bash
sudo certbot certonly --standalone --preferred-challenges http --agree-tos --no-eff-email \
  --email YOUR_EMAIL -d server.ta.example.com

sudo openssl pkcs12 -export \
  -out deployment/files/server.pfx \
  -inkey /etc/letsencrypt/live/server.ta.example.com/privkey.pem \
  -in /etc/letsencrypt/live/server.ta.example.com/fullchain.pem \
  -name server.ta.example.com \
  -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1 -passout pass:password
```

Certbot renews PEM files, not the PFX; a deploy hook must repeat the export and `docker compose restart tournament-assistant-server`. The JWT signing and BeatKhana keys are unaffected by certificate renewal.

## Upgrades and backup

Back up the persistent directory, then rebuild and recreate:

```bash
tar -czf "ta-files-$(date +%Y%m%d-%H%M%S).tar.gz" deployment/files

pwsh ./scripts/build-deployment.ps1 -ServerUrl https://server.ta.example.com -Version NEW_VERSION -DeploymentMode ReverseProxy -SkipCertificates
docker compose -f compose.yml up -d --force-recreate
docker compose -f compose.yml logs -f tournament-assistant-server
```

Do not delete `deployment/files` during an update.

## Troubleshooting

- **A file is missing from `/app/files`**: inspect `docker compose -f compose.yml config` and confirm the `deployment/files` bind mount.
- **Quest connects but cannot authenticate**: a generated placeholder BeatKhana key cannot verify production tokens. Set `TA_BEATKHANA_PUBLIC_KEY` (or `files/beatkhana-public.pem`) to BeatKhana's real public key.
- **Clients can't connect through the proxy**: the proxy host must have WebSocket support on and forward `/` to the one port; don't split `/api` to a different backend.
- **No replay data on `/live`**: enable replay streaming on the tournament and subscribe with the exact authenticated platform ID.
- **Viewer joining mid-song gets no map (or no saber)**: the server sends cached start metadata (and the `ta:saber` reference) to late joiners; make sure the server is on this version.
- **Tournaments still advertise an old port**: run `scripts/set-tournament-server.ps1` and restart the server.
