#pragma once

#include "TA/Models.hpp"
#include "TA/Song.hpp"

#include <string>
#include <vector>

// Turns TA models into the text the UI shows
namespace TA::UI::Format {
    std::string tournamentName(Tournament const& tournament);
    std::string tournamentSubtitle(Tournament const& tournament);
    std::string qualifierName(QualifierEvent const& qualifier);
    std::string teamName(Team const& team);
    std::string songName(GameplayParameters const& parameters, Song::SongDetails const& details);
    std::string difficultyName(int32_t difficulty);
    std::string characteristicName(GameplayParameters const& parameters);
    // e.g. "Standard · Expert+"
    std::string beatmapLabel(GameplayParameters const& parameters);
    // e.g. "120 BPM · 3:25 · 19 NJS"
    std::string songStats(GameplayParameters const& parameters, Song::SongDetails const& details);
    // e.g. "812 notes · 4 bombs · 31 walls"
    std::string objectStats(Song::SongDetails const& details);
    std::string modifiers(GameplayParameters const& parameters);
    std::string playerOptions(GameplayParameters const& parameters);
    std::string pause(GameplayParameters const& parameters);
    std::string plural(size_t count, std::string const& singular, std::string const& pluralForm);
    std::string score(int32_t value);
}
