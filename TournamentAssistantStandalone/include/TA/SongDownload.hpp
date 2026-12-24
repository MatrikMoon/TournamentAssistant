#pragma once

#include <string>
#include <vector>

// Getting a map's zip onto the headset and into the custom levels folder. Kept apart from Song.cpp, which needs the
// game, so it can be built and tested on a computer
namespace TA::SongDownload {
    struct Options {
        long connectTimeoutSeconds = 15;
        // A transfer slower than stallBytesPerSecond for stallSeconds is dropped and tried again, instead of waiting
        // out the whole timeout on a connection that has stopped moving
        long stallBytesPerSecond = 1024;
        long stallSeconds = 20;
        long totalTimeoutSeconds = 300;
        // How long to wait before each further try of the same url. Its size is the number of retries
        std::vector<int> retryDelaysMs = {1000, 3000};
    };

    struct Result {
        bool ok = false;
        std::string zip;
        std::string url;
        // One line per try, for the log
        std::vector<std::string> attempts;
        // Why the last try failed, in words that can be shown to the player
        std::string error;
    };

    // Where a map is looked for, in order: the coordinator's own host, BeatSaver's link for the map, then both of
    // BeatSaver's CDNs. Empty and repeated urls are left out
    std::vector<std::string> candidateUrls(std::string const& hash, std::string const& customHostUrl, std::string const& beatSaverUrl);

    // Downloads the first url that answers with a whole zip. A 404 moves on to the next url straight away, anything
    // else that goes wrong is tried again first
    Result downloadZip(std::vector<std::string> const& urls, Options const& options = {});

    // Extracts into stagingFolder and moves the map into targetFolder once all of it is there, so SongCore never
    // loads a half-extracted map and a failed extraction leaves nothing behind. A map wrapped in a folder of its own
    // is unwrapped
    bool install(std::string const& zip, std::string const& stagingFolder, std::string const& targetFolder, std::string& error);
}
