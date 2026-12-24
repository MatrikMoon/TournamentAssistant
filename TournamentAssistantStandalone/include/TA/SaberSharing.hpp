#pragma once

#include <array>
#include <cstdint>
#include <functional>
#include <future>
#include <optional>
#include <string>
#include <vector>

// Sharing the player's custom sabers with their tournament replays.
//
// The first time TournamentAssistant is opened, before it signs in, the player is asked whether they want to share their
// sabers; it only connects once they've answered. The answer becomes the default of the "Share Custom Sabers" modifier,
// and toggling the modifier changes it. Both are kept in Mods/TournamentAssistant/SaberSharing.json.
//
// While sharing is on, the saber selected in Qosmetics (a .whacker, which Qosmetics also makes from old .qsaber files)
// is uploaded to the server as soon as TournamentAssistant is connected, and its guid goes in the "sabers" custom field
// of the replay. The guid comes from the file's
// SHA-256, the same way the server and the PC plugin make it (TournamentAssistantShared/Sabers/SaberFiles.cs)
namespace TA::SaberSharing {
    constexpr char const* kSettingsPath = "/sdcard/ModData/com.beatgames.beatsaber/Mods/TournamentAssistant/SaberSharing.json";
    // The raw reference, kept exactly as before so any TARF decoder still reads it. The url/endpoint fields are
    // additive (see TournamentAssistantShared/Sabers/SaberFiles.cs), and kLiveExtensionId carries the whole
    // reference through live replay streaming.
    constexpr char const* kReplayCustomField = "sabers";
    constexpr char const* kReplayUrlField = "sabers_url";
    constexpr char const* kReplayEndpointField = "sabers_endpoint";
    constexpr char const* kLiveExtensionId = "ta:saber";
    constexpr size_t kMaxSaberSize = 100 * 1024 * 1024;

    constexpr char const* kConsentQuestion = "Would you like to share your custom saber file and put it into your recorded replay files?";
    constexpr char const* kConsentDetails = "If you say yes, the saber you play with is uploaded to the TournamentAssistant server and linked in your tournament replays, so anyone with access to a replay can download it. You can change this at any time with the \"Share Custom Sabers\" modifier.";
    constexpr char const* kWarningText = "WARNING: You are about to share your custom sabers with everyone who has access. Disable \"Share Custom Sabers\" in the modifiers tab";
    constexpr char const* kModifierName = "Share Custom Sabers";
    constexpr char const* kModifierHint = "Uploads your custom saber with your tournament replays, so anyone with access to the replay can download it";

    // True until the player has answered the question for this version
    bool consentNeeded();
    void answerConsent(bool share);

    // The state of the "Share Custom Sabers" modifier
    bool enabled();
    void setEnabled(bool enabled);

    // Called on the main thread whenever the answer or the modifier changes
    int addListener(std::function<void()> listener);
    void removeListener(int id);

    struct SaberFile {
        std::string path;
        std::string fileName;
    };

    // The saber selected in Qosmetics, nothing when the default sabers are used or Qosmetics isn't installed
    std::optional<SaberFile> currentSaber();

    // A shared saber: its content guid (the raw reference), plus where the file can be fetched. Mirrors
    // TournamentAssistantShared.Sabers.SaberReference. A reference with an empty guid means nothing is shared.
    struct SaberReference {
        std::string guid;
        std::string fileName;
        // The ready-made download url, e.g. https://host/api/sabers/{guid}
        std::string url;
        // The base the file is served from (everything up to the last '/'), so the file is at {endpoint}{guid}
        std::string endpoint;

        bool hasGuid() const { return !guid.empty(); }
        // The JSON payload of the live streaming extension (kLiveExtensionId); keys match SaberReference.FromJson
        std::string toJson() const;
    };

    // Everything up to and including the last '/' of a download url, empty when there's no url
    std::string endpointFromUrl(std::string const& url);

    // Starts hashing and uploading the current saber in the background, if sharing is on. Cheap to call often:
    // a saber already being uploaded or uploaded is reused, a different or changed file starts over
    void prepare();

    // prepare(), then what the replay should name: the uploaded saber's reference, or an empty one when there's
    // nothing to share or the upload failed. Wait on it from a background thread only
    std::shared_future<SaberReference> referenceForReplay();

    // The uploaded saber's reference if it is ready right now, nothing otherwise. Never blocks, so it is safe
    // to call on the main thread when live streaming starts (a still-uploading saber is simply left out)
    std::optional<SaberReference> completedReference();

    // Exposed for tests
    std::array<uint8_t, 32> sha256(uint8_t const* data, size_t size);
    std::string guidFromSha256(std::array<uint8_t, 32> const& hash);
}
