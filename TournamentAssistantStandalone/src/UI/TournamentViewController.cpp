#include "TA/TournamentViewController.hpp"

#include "TA/Client.hpp"
#include "TA/SaberSharing.hpp"
#include "TA/UI/ImageCache.hpp"
#include "TA/UI/TournamentApp.hpp"
#include "main.hpp"

#include "HMUI/FlowCoordinator.hpp"
#include "HMUI/ScreenSystem.hpp"
#include "HMUI/Touchable.hpp"
#include "HMUI/ViewController.hpp"
#include "GlobalNamespace/GameplayModifierToggle.hpp"
#include "GlobalNamespace/GameplayModifiersPanelController.hpp"
#include "GlobalNamespace/GameplaySetupViewController.hpp"
#include "GlobalNamespace/PlayerSettingsPanelController.hpp"
#include "HMUI/HoverTextSetter.hpp"
#include "TMPro/TextMeshProUGUI.hpp"
#include "UnityEngine/Events/UnityAction_1.hpp"
#include "UnityEngine/UI/Toggle.hpp"
#include "UnityEngine/CanvasGroup.hpp"
#include "UnityEngine/GameObject.hpp"
#include "UnityEngine/RectTransform.hpp"
#include "UnityEngine/Resources.hpp"
#include "UnityEngine/Transform.hpp"
#include "UnityEngine/UI/Button.hpp"
#include "UnityEngine/UI/LayoutElement.hpp"

#include "bsml/shared/BSML/MainThreadScheduler.hpp"
#include "custom-types/shared/delegate.hpp"
#include "paper2_scotland2/shared/string_convert.hpp"

#include <cstdint>
#include <optional>

DEFINE_TYPE(TA, TournamentViewController);

namespace {
    SafePtrUnity<TA::TournamentViewController> activeController;
    std::uint64_t controllerGeneration = 0;
    bool controllerInHierarchy = false;
    bool pendingPreservedResumeRefresh = false;

    // The app is owned by its GameObject, a child of the view controller. If Unity destroyed that, so is the app
    TA::UI::TournamentApp* app = nullptr;
    SafePtrUnity<UnityEngine::GameObject> appObject;

    // These survive the preserved-session path while gameplay replaces the
    // menu scene. Raw pointers remain truthy after Unity destroys that scene;
    // SafePtrUnity lets cleanup skip dead menu objects on the way back.
    SafePtrUnity<HMUI::FlowCoordinator> roomSidePanelFlowCoordinator;
    SafePtrUnity<GlobalNamespace::GameplayModifiersPanelController> roomModifiersPanelController;
    SafePtrUnity<GlobalNamespace::GameplaySetupViewController> roomGameplaySetupViewController;
    bool roomSidePanelVisible = false;
    bool roomModifierTogglesHidden = false;
    // TA's own "Share Custom Sabers" modifier, a copy of the Pro Mode toggle that only exists while the side panel is ours
    SafePtrUnity<UnityEngine::GameObject> shareSabersToggleObject;
    SafePtrUnity<UnityEngine::UI::Toggle> shareSabersToggle;
    int saberSharingListener = 0;
    std::optional<bool> backButtonInteractable;

    TA::UI::TournamentApp* liveApp() {
        return appObject ? app : nullptr;
    }

    HMUI::FlowCoordinator* owningFlowCoordinator(TA::TournamentViewController* controller) {
        if (!controller) return nullptr;

        auto coordinators = UnityEngine::Resources::FindObjectsOfTypeAll<HMUI::FlowCoordinator*>();
        for (auto* coordinator : coordinators) {
            if (!coordinator) continue;
            auto top = coordinator->get_topViewController();
            if (top.ptr() == static_cast<HMUI::ViewController*>(controller)) return coordinator;

            auto* mainControllers = coordinator->__cordl_internal_get__mainScreenViewControllers();
            if (!mainControllers) continue;
            auto count = mainControllers->get_Count();
            for (int32_t i = 0; i < count; ++i) {
                if (mainControllers->get_Item(i).ptr() == static_cast<HMUI::ViewController*>(controller)) return coordinator;
            }
        }

        PaperLogger.warn("No owning FlowCoordinator found for TournamentAssistant controller={}", static_cast<void*>(controller));
        return nullptr;
    }

    GlobalNamespace::GameplaySetupViewController* findGameplaySetupViewController() {
        auto controllers = UnityEngine::Resources::FindObjectsOfTypeAll<GlobalNamespace::GameplaySetupViewController*>();
        PaperLogger.info("Found {} GameplaySetupViewController instances", controllers.size());
        for (auto* controller : controllers) {
            if (controller) return controller;
        }
        return nullptr;
    }

    // hide/show modifier toggles without disabling their GameObject, since ModifiersCoreQuest clones them
    // and disabled clones never run Awake (causing a null crash)
    void setModifierToggleVisible(GlobalNamespace::GameplayModifierToggle* toggle, bool visible) {
        if (!toggle) return;
        auto* object = toggle->get_gameObject().ptr();
        if (!object) return;

        auto* canvasGroup = object->GetComponent<UnityEngine::CanvasGroup*>();
        if (!canvasGroup) {
            if (visible) return;
            canvasGroup = object->AddComponent<UnityEngine::CanvasGroup*>();
        }
        canvasGroup->set_alpha(visible ? 1.0f : 0.0f);
        canvasGroup->set_interactable(visible);
        canvasGroup->set_blocksRaycasts(visible);

        // exclude hidden toggles from layout so remaining ones collapse
        auto* layout = object->GetComponent<UnityEngine::UI::LayoutElement*>();
        if (!layout && !visible) layout = object->AddComponent<UnityEngine::UI::LayoutElement*>();
        if (layout) layout->set_ignoreLayout(!visible);
    }

    void syncShareSabersToggle() {
        if (shareSabersToggle) shareSabersToggle->SetIsOnWithoutNotify(TA::SaberSharing::enabled());
    }

    void destroyShareSabersToggle() {
        if (shareSabersToggleObject) UnityEngine::Object::Destroy(shareSabersToggleObject.ptr());
        shareSabersToggleObject.clear();
        shareSabersToggle.clear();
    }

    // A copy of the Pro Mode toggle, icon and all, placed right after it. The copy loses its GameplayModifierToggle so the game
    // doesn't reset its name to Pro Mode when it starts, and so nothing mistakes it for one of the game's modifiers
    void createShareSabersToggle(GlobalNamespace::GameplayModifierToggle* proMode) {
        if (shareSabersToggleObject) {
            syncShareSabersToggle();
            return;
        }
        if (!proMode) return;

        auto* clone = UnityEngine::Object::Instantiate(proMode->get_gameObject(), proMode->get_transform()->get_parent(), false).ptr();
        clone->set_name("TAShareCustomSabers");
        clone->get_transform()->SetSiblingIndex(proMode->get_transform()->GetSiblingIndex() + 1);

        auto* copiedModifier = clone->GetComponent<GlobalNamespace::GameplayModifierToggle*>();
        if (!copiedModifier) {
            UnityEngine::Object::Destroy(clone);
            return;
        }
        auto nameText = copiedModifier->__cordl_internal_get__nameText();
        auto multiplierText = copiedModifier->__cordl_internal_get__multiplierText();
        auto hoverText = copiedModifier->__cordl_internal_get__hoverTextSetter();
        auto toggle = copiedModifier->__cordl_internal_get__toggle();
        UnityEngine::Object::DestroyImmediate(copiedModifier);

        if (nameText) nameText->set_text(TA::SaberSharing::kModifierName);
        if (multiplierText) multiplierText->get_gameObject()->SetActive(false);
        if (hoverText) hoverText->set_text(TA::SaberSharing::kModifierHint);
        if (!toggle) {
            UnityEngine::Object::Destroy(clone);
            return;
        }

        toggle->SetIsOnWithoutNotify(TA::SaberSharing::enabled());
        toggle->onValueChanged->AddListener(custom_types::MakeDelegate<UnityEngine::Events::UnityAction_1<bool>*>(
            std::function<void(bool)>([](bool on) { TA::SaberSharing::setEnabled(on); })));

        // Pro Mode may be mid fade, the copy should simply be visible
        setModifierToggleVisible(proMode, true);
        if (auto* canvasGroup = clone->GetComponent<UnityEngine::CanvasGroup*>()) {
            canvasGroup->set_alpha(1.0f);
            canvasGroup->set_interactable(true);
            canvasGroup->set_blocksRaycasts(true);
        }
        clone->SetActive(true);

        shareSabersToggleObject = clone;
        shareSabersToggle = toggle.ptr();
        PaperLogger.info("Added the Share Custom Sabers modifier enabled={}", TA::SaberSharing::enabled());
    }

    void hideRoomSidePanelModifiers(GlobalNamespace::GameplayModifiersPanelController* controller) {
        if (!controller) return;
        if (roomModifierTogglesHidden) {
            syncShareSabersToggle();
            return;
        }
        auto toggles = controller->__cordl_internal_get__gameplayModifierToggles();
        PaperLogger.info("Hiding room modifier toggles count={}", toggles.size());
        GlobalNamespace::GameplayModifierToggle* proMode = nullptr;
        for (auto toggleRef : toggles) {
            auto* toggle = toggleRef.ptr();
            if (!toggle) continue;
            auto name = Paper::StringConvert::from_utf16(toggle->get_name());
            if (name == "ProMode") {
                proMode = toggle;
                continue;
            }
            setModifierToggleVisible(toggle, false);
        }
        createShareSabersToggle(proMode);
        roomModifierTogglesHidden = true;
    }

    void restoreRoomSidePanelModifiers() {
        // Outside TournamentAssistant the panel belongs to the game again, without TA's modifier
        destroyShareSabersToggle();
        if (!roomModifierTogglesHidden) return;

        // restore all toggles in the panel including custom ones cloned while hidden
        if (roomGameplaySetupViewController) {
            auto toggles = roomGameplaySetupViewController->GetComponentsInChildren<GlobalNamespace::GameplayModifierToggle*>(true);
            PaperLogger.info("Restoring room modifier toggles count={}", toggles.size());
            for (auto* toggle : toggles) setModifierToggleVisible(toggle, true);
        } else if (roomModifiersPanelController) {
            for (auto toggleRef : roomModifiersPanelController->__cordl_internal_get__gameplayModifierToggles()) {
                setModifierToggleVisible(toggleRef.ptr(), true);
            }
        }
        roomModifierTogglesHidden = false;
    }

    void clearRoomSidePanel() {
        if (!roomSidePanelVisible && !roomModifierTogglesHidden) return;

        PaperLogger.info("Clearing TournamentAssistant room side panel");
        if (roomSidePanelFlowCoordinator) {
            roomSidePanelFlowCoordinator->SetLeftScreenViewController(nullptr, HMUI::ViewController::AnimationType::None);
        }
        restoreRoomSidePanelModifiers();
        roomSidePanelVisible = false;
        roomSidePanelFlowCoordinator.clear();
        roomModifiersPanelController.clear();
        roomGameplaySetupViewController.clear();
    }

    void showRoomSidePanel(TA::TournamentViewController* controller) {
        if (!controller) return;
        auto* flowCoordinator = owningFlowCoordinator(controller);
        if (!flowCoordinator) return;

        auto* gameplaySetup = findGameplaySetupViewController();
        if (!gameplaySetup) {
            PaperLogger.warn("Cannot show room side panel because GameplaySetupViewController was not found");
            return;
        }

        auto* modifiers = gameplaySetup->__cordl_internal_get__gameplayModifiersPanelController().ptr();
        if (!modifiers) {
            auto allModifiers = UnityEngine::Resources::FindObjectsOfTypeAll<GlobalNamespace::GameplayModifiersPanelController*>();
            for (auto* candidate : allModifiers) {
                if (candidate) {
                    modifiers = candidate;
                    break;
                }
            }
        }

        if (roomSidePanelVisible &&
            roomSidePanelFlowCoordinator && roomSidePanelFlowCoordinator.ptr() == flowCoordinator &&
            roomModifiersPanelController && roomModifiersPanelController.ptr() == modifiers) {
            hideRoomSidePanelModifiers(modifiers);
            return;
        }

        clearRoomSidePanel();
        PaperLogger.info("Showing the TournamentAssistant side panel");
        gameplaySetup->Setup(
            true,
            true,
            true,
            false,
            GlobalNamespace::PlayerSettingsPanelController::PlayerSettingsPanelLayout::Singleplayer
        );
        flowCoordinator->SetLeftScreenViewController(gameplaySetup, HMUI::ViewController::AnimationType::In);
        roomSidePanelFlowCoordinator = flowCoordinator;
        roomModifiersPanelController = modifiers;
        roomGameplaySetupViewController = gameplaySetup;
        roomSidePanelVisible = true;
        hideRoomSidePanelModifiers(modifiers);
    }

    void setGlobalBackButtonInteractivity(bool enable) {
        auto systems = UnityEngine::Resources::FindObjectsOfTypeAll<HMUI::ScreenSystem*>();
        PaperLogger.info("Setting global back button interactivity={} screenSystems={}", enable, systems.size());
        for (auto* system : systems) {
            if (!system) continue;
            auto button = system->__cordl_internal_get__backButton();
            if (button) button->set_interactable(enable);
        }
    }

    void syncGlobalBackButtonFromClient() {
        auto hasMatch = TA::Client::instance().currentMatch().has_value();
        PaperLogger.info("Syncing global back button from client hasMatch={}", hasMatch);
        setGlobalBackButtonInteractivity(!hasMatch);
    }

    // Only touches the screen systems when the wanted state changes
    void applyBackButton(bool enable) {
        if (backButtonInteractable == enable) return;
        backButtonInteractable = enable;
        setGlobalBackButtonInteractivity(enable);
    }

    void refreshView() {
        if (!activeController || !controllerInHierarchy) return;
        if (auto* current = liveApp()) current->Rebuild();
    }

    void resetUiState() {
        PaperLogger.info("Resetting TournamentAssistant UI state");
        clearRoomSidePanel();
        pendingPreservedResumeRefresh = false;
    }

    void resumePreservedControllerWhenBackInMenu() {
        auto& client = TA::Client::instance();
        if (!client.inTournament() || client.activeSong().has_value()) return;
        if (pendingPreservedResumeRefresh) {
            PaperLogger.info("Preserved controller resume refresh is already pending");
            return;
        }

        pendingPreservedResumeRefresh = true;
        PaperLogger.info("Scheduling preserved TournamentAssistant controller resume refresh");
        BSML::MainThreadScheduler::ScheduleAfterTime(0.75f, [generation = controllerGeneration] {
            if (generation != controllerGeneration) return;
            pendingPreservedResumeRefresh = false;
            if (!activeController) return;
            if (!TA::Client::instance().inTournament() || TA::Client::instance().activeSong().has_value()) {
                PaperLogger.info("Skipping preserved resume refresh because client is no longer in a menu tournament state");
                syncGlobalBackButtonFromClient();
                return;
            }

            if (!activeController->get_isActivated() || !activeController->get_isInViewControllerHierarchy()) return;

            PaperLogger.info("Resuming preserved TournamentAssistant controller after gameplay/menu return");
            controllerInHierarchy = true;
            backButtonInteractable.reset();
            refreshView();
        });
    }

    void activateUiController(TA::TournamentViewController* controller) {
        // The answer to the saber question and the modifier both change what the app shows
        if (!saberSharingListener) {
            saberSharingListener = TA::SaberSharing::addListener([] {
                syncShareSabersToggle();
                refreshView();
            });
        }
        activeController = controller;
        ++controllerGeneration;
        backButtonInteractable.reset();
        TA::Client::instance().setUiCallback([generation = controllerGeneration] {
            // Client notifications already queued before closing the menu may
            // run after this same controller is reopened. Identity alone is
            // insufficient, so bind notifications to the activation as well.
            if (generation != controllerGeneration || !activeController) return;
            if (!controllerInHierarchy) {
                syncGlobalBackButtonFromClient();
                resumePreservedControllerWhenBackInMenu();
                return;
            }
            refreshView();
        });
    }

    // Everything outside the app's own canvas follows the snapshot: the left side panel and the back button.
    // The side panel is there while TournamentAssistant is open, so the Share Custom Sabers modifier can always be reached,
    // except while the saber question is up: that question is all TournamentAssistant shows until it's answered
    void applySnapshot(TA::UI::Snapshot const& snapshot) {
        if (!activeController || !controllerInHierarchy) return;
        applyBackButton(!snapshot.match.has_value());
        if (snapshot.page == TA::UI::Page::SaberConsent) clearRoomSidePanel();
        else showRoomSidePanel(activeController.ptr());

        // Upload the saber as soon as TournamentAssistant is connected, long before a song starts, so the replay and the
        // live stream only have to pick up its guid. Checked again on every page change, which catches a saber picked in
        // Qosmetics in the meantime
        static std::optional<TA::UI::Page> preparedForPage;
        if (snapshot.connected && snapshot.sharingSabers && preparedForPage != snapshot.page) {
            preparedForPage = snapshot.page;
            TA::SaberSharing::prepare();
        } else if (!snapshot.sharingSabers) {
            preparedForPage.reset();
        }
    }

    TA::UI::TournamentApp* ensureApp(TA::TournamentViewController* controller) {
        if (auto* current = liveApp()) return current;

        PaperLogger.info("Creating the TournamentAssistant app");
        app = new TA::UI::TournamentApp({
            .rebuilt = [](TA::UI::Snapshot const& snapshot) { applySnapshot(snapshot); },
        });
        appObject = app->Use(controller->get_transform());
        // Stretched over the view controller, so the layout follows when the screen resizes it
        if (auto* rect = app->ContentTransform()) {
            rect->set_anchorMin({0.0f, 0.0f});
            rect->set_anchorMax({1.0f, 1.0f});
            rect->set_pivot({0.5f, 0.5f});
            rect->set_anchoredPosition({0.0f, 0.0f});
            rect->set_sizeDelta({0.0f, 0.0f});
        }
        return app;
    }
}

void TA::TournamentViewController::DidActivate(bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling) {
    PaperLogger.info(
        "TournamentViewController::DidActivate firstActivation={} addedToHierarchy={} screenSystemEnabling={} this={}",
        firstActivation,
        addedToHierarchy,
        screenSystemEnabling,
        static_cast<void*>(this)
    );
    if (!addedToHierarchy && !screenSystemEnabling) {
        PaperLogger.info("DidActivate ignored because controller was neither added to hierarchy nor restored with the screen system");
        return;
    }
    controllerInHierarchy = true;
    pendingPreservedResumeRefresh = false;

    if (firstActivation) get_gameObject()->AddComponent<HMUI::Touchable*>();
    auto* current = ensureApp(this);
    activateUiController(this);

    auto& client = TA::Client::instance();
    if (client.inTournament() || client.currentMatch().has_value() || client.activeSong().has_value()) {
        PaperLogger.info("Preserving existing TournamentAssistant session on activation");
        current->Rebuild();
        TA::SaberSharing::prepare();
        return;
    }

    // A fresh session starts signing in and connecting straight away, unless the custom saber question hasn't been
    // answered yet: then the question is shown first and answering it connects (TournamentApp::AnswerSaberConsent)
    resetUiState();
    client.disconnect();
    current->ResetSession();
    if (TA::SaberSharing::consentNeeded()) {
        PaperLogger.info("Asking whether to share custom sabers before connecting");
        return;
    }
    client.connect();
}

void TA::TournamentViewController::DidDeactivate(bool removedFromHierarchy, bool screenSystemDisabling) {
    PaperLogger.info(
        "TournamentViewController::DidDeactivate removedFromHierarchy={} screenSystemDisabling={} this={}",
        removedFromHierarchy,
        screenSystemDisabling,
        static_cast<void*>(this)
    );
    if (!activeController || activeController.ptr() != this) return;
    controllerInHierarchy = false;
    auto& client = TA::Client::instance();
    auto preserveSession = client.activeSong().has_value() || client.currentMatch().has_value() || (screenSystemDisabling && client.inTournament());
    if (preserveSession) {
        PaperLogger.info(
            "TournamentAssistant deactivated during active tournament/gameplay; preserving socket and state activeSong={} currentMatch={} inTournament={}",
            client.activeSong().has_value(),
            client.currentMatch().has_value(),
            client.inTournament()
        );
        return;
    }

    PaperLogger.info("TournamentAssistant session ended; disconnecting for fresh reopen");
    client.setUiCallback(nullptr);
    ++controllerGeneration;
    activeController.clear();
    backButtonInteractable.reset();
    setGlobalBackButtonInteractivity(true);
    resetUiState();
    client.disconnect();
    TA::UI::ImageCache::Clear();
}
