# Change summary — single port, env config, non-expiring keys, saber URLs

Branch: `feat/websocket-client`. This change moves the server to a single port, moves all configuration to
`.env`, replaces expiring certificates in the auth path with a non-expiring RSA key, lets custom sabers be
referenced by URL (not just a guid) in replays and live streams, and makes file/tournament migrations
explicit scripts instead of startup behaviour. The PCVR plugin, Quest standalone, TypeScript client and
TournamentAssistantUI all follow the single-port architecture.

## 1. One port for everything

**What changed.** The server used four ports: raw TLS/TCP `8675`, a Fleck WebSocket `8676`, an OAuth
`HttpListener` `8677`, and a Kestrel REST API `8678`. It now serves **everything on one Kestrel port**
(`TA_PORT`, default `8675`) over plain http/ws, with a reverse proxy terminating TLS. Routing by path:

- `/` → main binary-WebSocket connection (game clients, website, replay publishers)
- `/live/u/{platformId}` and `/live/stats` → live replay / stats WebSockets
- `/api/...`, `/swagger`, `/bks` → REST API, explorer, BeatKhana routes
- `/oauth` → Discord OAuth callback

**Why.** The reverse proxy on `server.ta.artemis.shyyluna.dev` is configured for one endpoint, and the raw
TLS port could not pass through an HTTP proxy. One port means one `compose.yml`, one firewall rule, and TLS
handled entirely by the proxy.

**Key files.**
- `TournamentAssistantServer/Sockets/WebSocketConnection.cs` (new) — wraps `System.Net.WebSockets.WebSocket`
  (fragment reassembly, binary/text send, 200 MB ceiling).
- `TournamentAssistantServer/ASP/Middleware/WebSocketRoutingMiddleware.cs` (new) — routes WebSocket upgrades
  by path to the main connection / live replay / live stats; non-WebSocket requests fall through to MVC.
- `TournamentAssistantServer/Sockets/Server.cs`, `ConnectedUser.cs` — rewritten off Fleck/raw sockets onto
  `WebSocketConnection`; `AcceptMainConnection` / `AcceptLiveReplay` / `AcceptLiveStats` entry points.
- `TournamentAssistantServer/Sockets/OAuthServer.cs` + `PacketHandlers/OAuthController.cs` (new) — OAuth is an
  MVC controller at `/oauth` instead of a standalone `HttpListener`.
- `TournamentAssistantServer/Entry.cs`, `Startup.cs` — single Kestrel `ListenAnyIP(TA_PORT)`, `UseWebSockets`
  + the routing middleware before `UseRouting`.
- `compose.yml`, `TournamentAssistantServer/Dockerfile` — one service, one published port, `EXPOSE 8675`;
  removed `docker-compose.server.yml` and `docker-compose.direct-tls.yml`.

**Client side.** `TournamentAssistantShared/Constants.cs` sets `MASTER_PORT`, `MASTER_WEBSOCKET_PORT` and
`MASTER_API_PORT` to the one public port (443). The PC plugin already connects `wss://host/` on
`Server.WebsocketPort` and hits `/api` on the same host. `Scraper.cs` no longer hardcodes `8675` — it uses the
websocket port for connecting and `MASTER_PORT` for the master-server identity check. The Quest standalone
(`Constants.hpp`) uses `443` for both the websocket and API ports. The TypeScript client/UI already connect on
`websocketPort` at `/` and call `/api`, so only their stamped port defaults changed.

## 2. Configuration in `.env`

**What changed.** Configuration moved from `serverConfig.json` to environment variables read from `.env`.
`ServerConfig` is env-first with an optional read-only `serverConfig.json` fallback (never written back).
`.env.example` documents every key. `scripts/build-deployment.ps1` writes the deployment-specific keys into
`.env`, merging so existing secrets are preserved, and no longer writes the old multi-port `serverConfig.json`.

**Why.** One source of truth, no secrets in a JSON the build touches, and a single compose file driven by
`env_file: [.env]`.

**Key files.** `TournamentAssistantServer/ServerConfig.cs`, `.env.example`, `compose.yml`,
`scripts/build-deployment.ps1`.

## 3. Non-expiring RSA keys instead of expiring certificates

**What changed.** Token validation used `X509SecurityKey`, which checks the certificate's validity dates — an
expired key (e.g. the mock cert) produced `IDX10249` and broke auth. Validation now uses `RsaSecurityKey`
(the raw RSA key, no dates). The server signs the tokens it issues with a non-expiring RSA private key from
`TA_JWT_PRIVATE_KEY` (or a generated, persisted `files/jwt-private.pem`). BeatKhana sign-in tokens are
verified with `TA_BEATKHANA_PUBLIC_KEY`; legacy player/mock tokens fall back to the public half of the
existing `.pfx` files. Bot tokens are now signed with the server key (10-year expiry) and accepted for
back-compat.

**Why.** Auth should not break because a certificate aged out; the request was explicitly to use a key that
doesn't expire.

**Key files.** `TournamentAssistantServer/AuthorizationService.cs`, `ServerConfig.cs`,
`Utilities/RSAUtilities.cs` (PEM import/export and RSA generation for netcoreapp3.1, which lacks
`ImportFromPem`).

## 4. Custom sabers from a URL

**What changed.** A saber can now be referenced by URL, not only by guid, while staying backward-compatible.
The TARF header custom fields keep `sabers` (the guid, the raw reference, unchanged so every existing decoder
still reads it) and add two optional fields: `sabers_url` (ready-made download URL) and `sabers_endpoint`
(base, so the file is at `{endpoint}{guid}`). A shared `SaberReference {Guid, FileName, Url, Endpoint}` type
carries this everywhere.

For **live replay streaming** the whole reference travels as the `ReplayStreamStart` extension `ta:saber`
(JSON payload), reusing the existing `replay_extensions` mechanism so no cross-language proto regeneration was
needed. The server parses it from the stream start, caches it, and hands it to viewers — including viewers
that join mid-stream. Both the PCVR plugin and the Quest standalone upload the selected saber in the
background as soon as they're signed in (only if saber sharing is enabled), again when another saber is picked,
and check it once more when a song loads, so the reference is ready long before gameplay. The question whether to
share is asked once, inside the TournamentAssistant menu before it signs in, never over the main menu.

**Why.** Decoders and viewers need to fetch the actual saber file, not just know its guid, and late joiners to
a live stream must still be able to get it.

**Key files.** `TournamentAssistantShared/Sabers/SaberFiles.cs` (`SaberReference`, the field/extension
constants); server `Sockets/Server.cs`, `Models/LiveReplayStatus.cs`; plugin
`Utilities/SaberSharing.cs`, `Behaviors/ReplayRecorder.cs`, `Behaviors/ReplayStreamer.cs`; standalone
`SaberSharing.{hpp,cpp}`, `ReplayRecording.cpp`, `ReplayStreaming.cpp`, `Client.{hpp,cpp}`, `Protobuf.cpp`,
`Models.hpp`; `TARF/Program.cs` (the `info` command prints the saber reference).

## 5. Migrations are scripts, not startup

**What changed.** The startup `Task.Run` that migrated local files and Postgres replays into S3 on every boot
was removed. Migration is now three one-shot server CLI modes — `--migrate-files`, `--migrate-replays`,
`--set-tournament-server <address> <port> [websocketPort] [serverName]` — wrapped by
`scripts/migrate-files-to-s3.ps1` and `scripts/set-tournament-server.ps1`, which run them in a throwaway
container sharing the live `.env` and `deployment/files` volume. `set-tournament-server` points every
tournament at the single public endpoint (for the move to 443).

**Why.** A freshly configured server should never touch the database or object storage on its own; migrations
should be deliberate. Explicitly requested.

**Key files.** `TournamentAssistantServer/TAServer.cs` (removed the startup task; added `RunFileMigration` and
`SetTournamentServer`), `Entry.cs` (CLI dispatch), `scripts/migrate-files-to-s3.ps1`,
`scripts/set-tournament-server.ps1`.

## 6. Replays: SQLite metadata, files on S3, no Postgres

**What changed.** The Postgres `ta_replays` store is gone from the runtime. Replays now follow the same pattern
as tournaments and users: a SQLite metadata database (`files/ReplayDatabase.db`) holds one row per replay, and
the `.tarf` file lives in object storage through `FileService` (S3, or local `FileServerContent` without S3).
`TA_REPLAY_DATABASE_URL` is no longer read — it is out of `.env` and `.env.example`. Importing an old Postgres
archive is a one-time, opt-in step: `--migrate-replays <postgres-url>` (and `-PostgresUrl` on
`migrate-files-to-s3.ps1`), with the URL passed on the command line only.

**Why.** No service should depend on Postgres just to keep replay metadata; metadata belongs in the same kind
of SQLite database every other entity already uses, with the bytes in the bucket. Explicitly requested.

**Key files.** `TournamentAssistantServer/Database/Models/Replay.cs`,
`TournamentAssistantServer/Database/Contexts/ReplayDatabaseContext.cs`,
`TournamentAssistantServer/Replays/ReplayStorage.cs` (SQLite + `FileService`, plus `ImportFromPostgres`),
`Database/DatabaseService.cs`, `ServerConfig.cs` (dropped `ReplayDatabaseUrl`), `Entry.cs`, `.env.example`.

## 7. Connections that silently die, and map downloads

**What changed.** A connection that dies without closing (Wi-Fi drops, the headset sleeps, a proxy in between
keeps its side open) is now noticed on both ends within a minute:

- The server drops a game client (PC plugin or Quest, recognised by its player token) after 30 seconds without a
  packet. They heartbeat every 10 seconds from their own thread. Websites keep the old rule (only once the socket
  is gone), since browsers slow background tabs' timers to once a minute.
- Server sends give up after 30 seconds and closes after 5. A client that stopped reading used to stall every
  broadcast, because `Broadcast` waits for all sends.
- The PC client pings after 15 quiet seconds and drops the connection after 45. The Quest client drops it after 45
  seconds without a byte (the server's keep-alive arrives every 15).

Map downloads retry and fall back instead of failing on the first error. The Quest tries the custom host, then
BeatSaver's own link for that version, then `r2cdn.beatsaver.com` and `cdn.beatsaver.com`, each with two retries;
a 404 moves straight to the next host and a stalled transfer is dropped after 20 seconds. It checks that the
answer is a zip, extracts into a staging folder, unwraps a zip that holds one folder, requires `Info.dat` and only
then moves the folder into place, so a failed download never leaves a half-written map. It waits on SongCore's
refresh future instead of a fixed 5 seconds and refreshes once more when the map still isn't there. Two requests for
the same map share one download. The PC plugin tries the custom host and both BeatSaver CDNs with retries, checks
for a zip and deletes a half-extracted folder.

**Why.** Without it a player whose network blipped stayed "connected" for about 15 minutes (TCP's own give-up time
on Linux and Android), as a ghost in the tournament next to their reconnected self, and one BeatSaver hiccup failed
a map load in the middle of a match.

**Key files.** `TournamentAssistantServer/Sockets/{Server,ConnectedUser,WebSocketConnection}.cs`,
`PacketService/PacketService.cs`; `TournamentAssistantShared/Sockets/Client.cs`;
`TournamentAssistant/Utilities/SongDownloader.cs`; standalone `WebSocket.{hpp,cpp}`, `SongDownload.{hpp,cpp}`,
`Song.cpp`.

## 8. Team and pool updates, and one more origin

**What changed.** `UpdateTeam` saved the tournament's guid, name and image into the team's row, and `UpdatePool`
saved the tournament's image into the pool's row. Both now save the team's and pool's own values.
`https://ta.beatkhana.com` is allowed as a CORS origin next to the others.

**Why.** After one team rename the row no longer had the team's guid, so the next update threw "Sequence contains
no elements" and removing the team threw a null reference, both on unobserved tasks, while the in-memory state
looked fine until a restart. After a restart the team came back named after the tournament. Rows written by the
old code keep the wrong values and need fixing by hand.

**Key files.** `TournamentAssistantServer/Database/Contexts/TournamentDatabaseContext.cs`, `Startup.cs`.

## How it was tested

- **Server** (`TournamentAssistantServer`, netcoreapp3.1 via the .NET 9 SDK): builds clean, 0 errors —
  including the new middleware, OAuth controller, `WebSocketConnection`, the RSA-key auth path, and the
  `--migrate-files` / `--migrate-replays` / `--set-tournament-server` CLI modes.
- **Shared** (`TournamentAssistantShared`, netstandard2.0) and **TARF** (net8.0): build clean, 0 errors,
  covering `SaberReference`, the single-port constants, the `Scraper` port changes and the TARF `info` output.
- **PowerShell scripts**: all three (`build-deployment.ps1`, `migrate-files-to-s3.ps1`,
  `set-tournament-server.ps1`) parse clean with the PowerShell AST parser.
- **Server deploy + single-port connectivity**: verified on `server.ta.artemis.shyyluna.dev`. The image builds
  and runs with no Postgres dependency; the public endpoint is reachable through the reverse proxy (`/` 404s a
  plain GET, the download route returns 401 unauthenticated — both reaching the TA server). The Postgres
  containers were left untouched (`--no-deps`).
- **Replay store (SQLite + S3)**: the one-time `--migrate-replays` import moved the three old `ta_replays` rows
  into `files/ReplayDatabase.db`, keeping their existing S3 keys (already indexed in `FileDatabase.db`), and
  `TA_REPLAY_DATABASE_URL` was removed from the deployed `.env`.

- **Quest standalone**: builds with CMake and Ninja (`RelWithDebInfo`), 0 warnings. Its WebSocket, protobuf,
  saber hash and map download code also ran natively on macOS under AddressSanitizer and UBSan against a local
  TLS server: connect in about 50 ms; sabers of 200 KB, 5 MB and 40 MB stored, with re-uploads answered "already
  stored", so its SHA-256 guid matches the server's; 12 sockets held for 150 seconds; 12 of 12 noticed the server
  stopping; 12 of 12 noticed a proxy going silent within 45 seconds, and nothing was dropped while idle. The map
  download ran against a flaky local server (500s, 404s, HTML instead of a zip, stalls, cut-off transfers, flat,
  wrapped, corrupt and `Info.dat`-less zips, 16 at once) and against the real BeatSaver CDNs.
- **Shared client (what the PC plugin runs)**: 40 clients connected in about a second and held for 4 minutes with
  no disconnects. Sabers of 300 KB to 60 MB uploaded, came back "already stored" the second time and downloaded
  byte-identical. Through a proxy that went silent all 12 clients dropped within 54 seconds, and none dropped
  while idle.
- **Server**: dropped all 12 silent game clients 30 seconds after the proxy went quiet.
- **Team and pool updates**: every client call ShyyTAUI makes ran against a local server built from `master`, with
  two mock players. Team image updates and team removal failed until the `UpdateTeam` fix was applied there, then
  all 85 checks passed.

## Not compiled in this environment

- **Quest `.qmod`**: packaging needs `qpm s qmod`.
- **PCVR plugin**: needs Beat Saber reference assemblies (`build-all-versions.ps1`); not built here. Every plugin
  file passes a syntax-only compile, and `SongDownloader.cs` compiles against stand-ins for the Unity and SongCore
  types it uses.
- **TypeScript client / Tauri UI**: need npm/protoc/cargo; `build-deployment.ps1` stamps the single public
  port into their sources at build time, so the committed submodule defaults are not relied on for the
  deployment.
