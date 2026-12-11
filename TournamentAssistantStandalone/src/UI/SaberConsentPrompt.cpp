// The question about sharing custom sabers, shown over the main menu the first time this version runs.
// It has no close button and stays until it's answered. TournamentApp asks the same question and can't be used before
#include "TA/UI/SaberConsentPrompt.hpp"

#include "TA/SaberSharing.hpp"
#include "main.hpp"

#include "GlobalNamespace/MainMenuViewController.hpp"
#include "HMUI/CurvedTextMeshPro.hpp"
#include "TMPro/TextAlignmentOptions.hpp"
#include "TMPro/FontStyles.hpp"
#include "UnityEngine/GameObject.hpp"
#include "UnityEngine/Quaternion.hpp"
#include "UnityEngine/RectTransform.hpp"
#include "UnityEngine/Transform.hpp"
#include "UnityEngine/UI/Button.hpp"

#include "bsml/shared/BSML-Lite.hpp"
#include "bsml/shared/BSML/FloatingScreen/FloatingScreen.hpp"

namespace TA::UI::SaberConsentPrompt {
    namespace {
        SafePtrUnity<UnityEngine::GameObject> screenObject;
        int listenerId = 0;

        constexpr UnityEngine::Color kRed{1.0f, 0.25f, 0.25f, 1.0f};

        HMUI::CurvedTextMeshPro* addText(UnityEngine::Transform* parent, std::string const& text, float size, UnityEngine::Vector2 position, UnityEngine::Vector2 area, UnityEngine::Color color, bool bold) {
            auto* label = BSML::Lite::CreateText(parent, text, bold ? TMPro::FontStyles::Bold : TMPro::FontStyles::Normal, size, position, area);
            label->set_alignment(TMPro::TextAlignmentOptions::Center);
            label->set_enableWordWrapping(true);
            label->set_color(color);
            return label;
        }

        void close() {
            if (screenObject) UnityEngine::Object::Destroy(screenObject.ptr());
            screenObject.clear();
        }

        void answer(bool share) {
            close();
            SaberSharing::answerConsent(share);
        }
    }

    void Show() {
        if (!SaberSharing::consentNeeded()) {
            close();
            return;
        }
        if (screenObject) {
            screenObject->SetActive(true);
            return;
        }

        PaperLogger.info("Asking whether to share custom sabers");
        // In front of the main menu, a little lower than eye height so it doesn't hide the menu's title
        auto* screen = BSML::FloatingScreen::CreateFloatingScreen({120.0f, 62.0f}, false, {0.0f, 1.45f, 2.55f}, UnityEngine::Quaternion::Euler(8.0f, 0.0f, 0.0f), 0.0f, true);
        screenObject = screen->get_gameObject();
        auto* root = screen->get_transform().ptr();

        addText(root, "TournamentAssistant", 5.5f, {0.0f, 24.0f}, {110.0f, 8.0f}, kRed, true);
        addText(root, SaberSharing::kConsentQuestion, 4.4f, {0.0f, 12.0f}, {110.0f, 14.0f}, {1.0f, 1.0f, 1.0f, 1.0f}, true);
        addText(root, SaberSharing::kConsentDetails, 3.0f, {0.0f, -4.0f}, {108.0f, 18.0f}, {1.0f, 1.0f, 1.0f, 0.75f}, false);

        BSML::Lite::CreateUIButton(root, "Yes, share my sabers", "PracticeButton", {-28.0f, -22.0f}, {48.0f, 10.0f}, [] { answer(true); });
        BSML::Lite::CreateUIButton(root, "No, keep them private", "PracticeButton", {28.0f, -22.0f}, {48.0f, 10.0f}, [] { answer(false); });

        // Answering inside TournamentAssistant closes this one too
        if (!listenerId) {
            listenerId = SaberSharing::addListener([] {
                if (!SaberSharing::consentNeeded()) close();
            });
        }
    }
}

MAKE_HOOK_MATCH(TA_MainMenuViewController_DidActivate, &GlobalNamespace::MainMenuViewController::DidActivate, void,
                GlobalNamespace::MainMenuViewController* self, bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling) {
    TA_MainMenuViewController_DidActivate(self, firstActivation, addedToHierarchy, screenSystemEnabling);
    TA::UI::SaberConsentPrompt::Show();
}

namespace TA::UI::SaberConsentPrompt {
    void installHooks() {
        INSTALL_HOOK(PaperLogger, TA_MainMenuViewController_DidActivate);
    }
}
