#include "TA/UI/Format.hpp"

#include <cmath>

namespace TA::UI::Format {
    namespace {
        std::string join(std::vector<std::string> const& parts, std::string const& separator) {
            std::string result;
            for (size_t i = 0; i < parts.size(); ++i) {
                if (i > 0) result += separator;
                result += parts[i];
            }
            return result;
        }

        float defaultNjs(int32_t difficulty) {
            switch (difficulty) {
            case 0: return 10.0f;
            case 1: return 10.0f;
            case 2: return 12.0f;
            case 3: return 15.0f;
            case 4: return 19.0f;
            case 5: return 12.0f;
            case 7: return 15.0f;
            case 9: return 19.0f;
            default: return 0.0f;
            }
        }

        std::string trimNumber(float value) {
            auto rounded = std::round(value * 10.0f) / 10.0f;
            auto text = std::to_string(rounded);
            text.erase(text.find_last_not_of('0') + 1);
            if (!text.empty() && text.back() == '.') text.pop_back();
            return text;
        }
    }

    std::string tournamentName(Tournament const& tournament) {
        if (!tournament.settings.tournamentName.empty()) return tournament.settings.tournamentName;
        if (!tournament.guid.empty()) return tournament.guid;
        return "Tournament";
    }

    std::string tournamentSubtitle(Tournament const& tournament) {
        if (!tournament.server.name.empty()) return tournament.server.name;
        if (!tournament.server.address.empty()) return tournament.server.address + ":" + std::to_string(tournament.server.websocketPort);
        return plural(tournament.users.size(), "player", "players") + " · " +
               plural(tournament.matches.size(), "match", "matches") + " · " +
               plural(tournament.qualifiers.size(), "qualifier", "qualifiers");
    }

    std::string qualifierName(QualifierEvent const& qualifier) {
        if (!qualifier.name.empty()) return qualifier.name;
        if (!qualifier.guid.empty()) return qualifier.guid;
        return "Qualifier";
    }

    std::string teamName(Team const& team) {
        return team.name.empty() ? team.guid : team.name;
    }

    std::string songName(GameplayParameters const& parameters, Song::SongDetails const& details) {
        if (!details.name.empty()) return details.name;
        if (!parameters.beatmap.name.empty()) return parameters.beatmap.name;
        if (!parameters.beatmap.levelId.empty()) return parameters.beatmap.levelId;
        return "Song";
    }

    std::string difficultyName(int32_t difficulty) {
        switch (difficulty) {
        case 0: return "Easy";
        case 1: return "Normal";
        case 2: return "Hard";
        case 3: return "Expert";
        case 4: return "Expert+";
        case 5: return "Hard";
        case 7: return "Expert";
        case 9: return "Expert+";
        default: return std::to_string(difficulty);
        }
    }

    std::string characteristicName(GameplayParameters const& parameters) {
        auto const& name = parameters.beatmap.characteristic.serializedName;
        return name.empty() ? "Standard" : name;
    }

    std::string beatmapLabel(GameplayParameters const& parameters) {
        return characteristicName(parameters) + " · " + difficultyName(parameters.beatmap.difficulty);
    }

    std::string songStats(GameplayParameters const& parameters, Song::SongDetails const& details) {
        std::vector<std::string> parts;
        parts.push_back(details.bpm > 0.0f ? trimNumber(details.bpm) + " BPM" : "? BPM");
        if (details.duration > 0) {
            auto seconds = details.duration % 60;
            parts.push_back(std::to_string(details.duration / 60) + ":" + (seconds < 10 ? "0" : "") + std::to_string(seconds));
        } else {
            parts.emplace_back("?:??");
        }
        auto njs = details.njs > 0.0f ? details.njs : defaultNjs(parameters.beatmap.difficulty);
        parts.push_back(njs > 0.0f ? trimNumber(njs) + " NJS" : "? NJS");
        return join(parts, " · ");
    }

    std::string objectStats(Song::SongDetails const& details) {
        return plural(details.notes, "note", "notes") + " · " +
               plural(details.bombs, "bomb", "bombs") + " · " +
               plural(details.walls, "wall", "walls");
    }

    std::string modifiers(GameplayParameters const& parameters) {
        std::vector<std::string> labels;
        auto options = parameters.gameplayModifiers.options;
        if (parameters.disableFail || (options & GameOptions::NoFail) != 0 || (options & GameOptions::DemoNoFail) != 0) labels.emplace_back("No Fail");
        if ((options & GameOptions::NoBombs) != 0) labels.emplace_back("No Bombs");
        if ((options & GameOptions::NoArrows) != 0) labels.emplace_back("No Arrows");
        if ((options & GameOptions::NoObstacles) != 0 || (options & GameOptions::DemoNoObstacles) != 0) labels.emplace_back("No Walls");
        if ((options & GameOptions::InstaFail) != 0) labels.emplace_back("Insta Fail");
        if ((options & GameOptions::BatteryEnergy) != 0) labels.emplace_back("Battery Energy");
        if ((options & GameOptions::GhostNotes) != 0) labels.emplace_back("Ghost Notes");
        if ((options & GameOptions::DisappearingArrows) != 0) labels.emplace_back("Disappearing Arrows");
        if ((options & GameOptions::SmallCubes) != 0) labels.emplace_back("Small Notes");
        if ((options & GameOptions::ProMode) != 0) labels.emplace_back("Pro Mode");
        if ((options & GameOptions::StrictAngles) != 0) labels.emplace_back("Strict Angles");
        if ((options & GameOptions::SlowSong) != 0) labels.emplace_back("Slower Song");
        if ((options & GameOptions::FastSong) != 0) labels.emplace_back("Faster Song");
        if ((options & GameOptions::SuperFastSong) != 0) labels.emplace_back("Super Fast Song");
        if (labels.empty()) return "None";
        return join(labels, ", ");
    }

    std::string playerOptions(GameplayParameters const& parameters) {
        std::vector<std::string> labels;
        auto options = parameters.playerSettings.options;
        if ((options & 1) != 0) labels.emplace_back("Left handed");
        if ((options & 2) != 0) labels.emplace_back("Static lights");
        if ((options & 4) != 0) labels.emplace_back("No HUD");
        if ((options & 8) != 0) labels.emplace_back("Advanced HUD");
        if ((options & 16) != 0) labels.emplace_back("Reduce debris");
        if ((options & 256) != 0) labels.emplace_back("Hide note spawn effect");
        if (labels.empty()) return options == 0 ? "Your own settings" : "Set by the coordinator";
        return join(labels, ", ");
    }

    std::string pause(GameplayParameters const& parameters) {
        return parameters.disablePause ? "Disabled" : "Allowed";
    }

    std::string plural(size_t count, std::string const& singular, std::string const& pluralForm) {
        return std::to_string(count) + " " + (count == 1 ? singular : pluralForm);
    }

    std::string score(int32_t value) {
        auto digits = std::to_string(value < 0 ? -value : value);
        std::string result;
        for (size_t i = 0; i < digits.size(); ++i) {
            if (i > 0 && (digits.size() - i) % 3 == 0) result += ',';
            result += digits[i];
        }
        return value < 0 ? "-" + result : result;
    }
}
