#pragma once

#include "custom-types/shared/macros.hpp"
#include "HMUI/ViewController.hpp"

// Hosts the ReactiveUI TournamentApp and ties it to the game: the side panel, the back button, and keeping
// the session alive through gameplay
DECLARE_CLASS_CODEGEN(TA, TournamentViewController, HMUI::ViewController) {
    DECLARE_OVERRIDE_METHOD_MATCH(void, DidActivate, &HMUI::ViewController::DidActivate, bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling);
    DECLARE_OVERRIDE_METHOD_MATCH(void, DidDeactivate, &HMUI::ViewController::DidDeactivate, bool removedFromHierarchy, bool screenSystemDisabling);
};
