#pragma once

// Asks the player whether to share their custom sabers, over the main menu, until they answer. See TA/SaberSharing.hpp
namespace TA::UI::SaberConsentPrompt {
    void installHooks();
    // Shows the question if it hasn't been answered yet, main thread only
    void Show();
}
