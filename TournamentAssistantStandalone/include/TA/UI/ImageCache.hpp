#pragma once

#include "UnityEngine/Sprite.hpp"
#include "reactive/state/State.hpp"

#include <functional>
#include <memory>
#include <string>

namespace TA::UI::ImageCache {
    // Downloads each url once per session. The callback runs on the main thread, right away for a cached
    // image, and gets null if the download failed.
    void Load(std::string const& url, std::function<void(UnityEngine::Sprite*)> callback);

    // Frees every cached sprite and texture. Images showing one fall back to their placeholder first
    void Clear();

    // Changes on every Clear, so images can drop sprites that are about to be destroyed
    std::shared_ptr<reactive::State<int>> Generation();

    // TA server file ids become full urls; full urls pass through
    std::string TournamentFileUrl(std::string const& imageId);
}
