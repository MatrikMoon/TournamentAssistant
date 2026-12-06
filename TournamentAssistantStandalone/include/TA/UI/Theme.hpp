#pragma once

#include "UnityEngine/Color.hpp"
#include "reactive/beatsaber/BeatSaberStyle.hpp"

// One place for the colours and sizes the TournamentAssistant UI uses
namespace TA::UI::Theme {
    inline constexpr UnityEngine::Color kText{1.0f, 1.0f, 1.0f, 1.0f};
    inline constexpr UnityEngine::Color kTextSecondary{1.0f, 1.0f, 1.0f, 0.68f};
    inline constexpr UnityEngine::Color kTextMuted{1.0f, 1.0f, 1.0f, 0.45f};

    inline constexpr UnityEngine::Color kAccent{0.33f, 0.70f, 1.0f, 1.0f};
    inline constexpr UnityEngine::Color kSuccess{0.40f, 0.88f, 0.55f, 1.0f};
    inline constexpr UnityEngine::Color kWarning{1.0f, 0.78f, 0.33f, 1.0f};
    inline constexpr UnityEngine::Color kDanger{1.0f, 0.42f, 0.42f, 1.0f};

    // surfaces, layered on top of the game's own dark view background
    inline constexpr UnityEngine::Color kPanel{0.0f, 0.0f, 0.0f, 0.35f};
    inline constexpr UnityEngine::Color kCard{1.0f, 1.0f, 1.0f, 0.06f};
    inline constexpr UnityEngine::Color kCardHover{1.0f, 1.0f, 1.0f, 0.14f};
    inline constexpr UnityEngine::Color kCardSelected{0.33f, 0.70f, 1.0f, 0.30f};
    inline constexpr UnityEngine::Color kCardSelectedHover{0.33f, 0.70f, 1.0f, 0.42f};
    inline constexpr UnityEngine::Color kPlaceholder{1.0f, 1.0f, 1.0f, 0.08f};
    inline constexpr UnityEngine::Color kScrim{0.0f, 0.0f, 0.0f, 0.75f};
    inline constexpr UnityEngine::Color kModal{0.07f, 0.08f, 0.11f, 0.97f};

    inline constexpr float kTitleSize = 5.6f;
    inline constexpr float kHeadingSize = 4.4f;
    inline constexpr float kBodySize = 3.2f;
    inline constexpr float kCaptionSize = 2.6f;
    inline constexpr float kSmallSize = 2.2f;

    inline constexpr float kGap = 1.5f;
    inline constexpr float kPadding = 2.0f;
    inline constexpr float kButtonHeight = 7.0f;

    inline UnityEngine::Color WithAlpha(UnityEngine::Color color, float alpha) {
        color.a = alpha;
        return color;
    }

    // the game's button style, tinted with a solid fill so the main action stands out
    inline reactive::beatsaber::BsButtonColors PrimaryButtonColors() {
        auto colors = reactive::beatsaber::BeatSaberStyle::ButtonColors;
        colors.backgroundColors.colors = {
            .color = UnityEngine::Color{0.20f, 0.52f, 0.86f, 0.85f},
            .hoveredColor = UnityEngine::Color{0.33f, 0.66f, 1.0f, 1.0f},
            .activeColor = UnityEngine::Color{0.45f, 0.75f, 1.0f, 1.0f},
            .notInteractableColor = UnityEngine::Color{0.15f, 0.20f, 0.28f, 0.5f},
        };
        colors.contentColors = {
            .color = UnityEngine::Color{1.0f, 1.0f, 1.0f, 1.0f},
            .notInteractableColor = UnityEngine::Color{1.0f, 1.0f, 1.0f, 0.4f},
        };
        return colors;
    }
}
