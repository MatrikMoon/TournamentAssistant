#pragma once

#include <cstdint>
namespace TA {
    // Quest standalone connects to the configured TA server with a BeatKhana game token. The token comes from
    // signing in with a code at beatkhana.com/otp and is kept on the headset until it runs out.
    constexpr const char* kServerHost = "server.tournamentassistant.net";
    // Everything is on one port now: the WebSocket (path "/"), the REST API (/api), /live, /swagger and oauth all
    // share it. A reverse proxy terminates TLS, so this is the public https/wss port (443). build-deployment.ps1
    // stamps the real host and port for a given deployment.
    constexpr int kServerWebsocketPort = 443;
    constexpr int kMasterApiPort = 443;
    constexpr int kClientVersion = 1600;
    constexpr const char* kBeatKhanaDeviceCodeUrl = "https://api.beatkhana.com/game/otp";
    constexpr const char* kBeatKhanaDeviceCodePollUrl = "https://api.beatkhana.com/game/otp/poll";
    constexpr const char* kBeatKhanaTokenPath = "/sdcard/ModData/com.beatgames.beatsaber/Mods/TournamentAssistant/beatkhana_DO_NOT_SHARE.scary";
    constexpr const char* kLatestStandaloneVersionUrl = "https://api.beatkhana.com/game/ta/standalone/latest-version";
    constexpr const char* kDownloadUrl = "https://download.tournamentassistant.net";

    constexpr const char* kModList[] = {
        "TournamentAssistant Standalone",
        "SongCore"
    };
}
