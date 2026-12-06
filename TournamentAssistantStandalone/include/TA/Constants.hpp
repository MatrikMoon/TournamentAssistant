#pragma once

#include <cstdint>
namespace TA {
    // Quest standalone connects to the configured TA server with a BeatKhana game token. The token comes from
    // signing in with a code at beatkhana.com/otp and is kept on the headset until it runs out.
    constexpr const char* kServerHost = "server.tournamentassistant.net";
    // The server's WebSocket port (MASTER_WEBSOCKET_PORT on PC). Its raw TLS port, 8675, is only for older clients
    constexpr int kServerWebsocketPort = 8676;
    constexpr int kMasterApiPort = 8678;
    constexpr int kClientVersion = 1500;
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
