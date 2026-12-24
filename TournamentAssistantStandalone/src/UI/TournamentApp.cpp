#include "TA/UI/TournamentApp.hpp"

#include "TA/Client.hpp"
#include "TA/SaberSharing.hpp"
#include "TA/UI/Theme.hpp"
#include "main.hpp"

#include <algorithm>

using namespace reactive;

namespace TA::UI {
    namespace {
        constexpr auto kJoiningStatus = "Joining tournament...";
        constexpr size_t kLeaderboardRows = 10;

        Tournament const* findTournament(std::vector<Tournament> const& tournaments, std::string const& id) {
            if (id.empty()) return nullptr;
            auto it = std::find_if(tournaments.begin(), tournaments.end(), [&](Tournament const& item) { return item.guid == id; });
            return it == tournaments.end() ? nullptr : &*it;
        }

        QualifierEvent const* findQualifier(Tournament const& tournament, std::string const& id) {
            auto it = std::find_if(tournament.qualifiers.begin(), tournament.qualifiers.end(), [&](QualifierEvent const& item) { return item.guid == id; });
            return it == tournament.qualifiers.end() ? nullptr : &*it;
        }

        bool hasTeams(Tournament const& tournament) {
            return tournament.settings.enableTeams && !tournament.settings.teams.empty();
        }

        bool qualifierDisablesScoreSubmission(QualifierEvent const& qualifier) {
            return (qualifier.flags & 2) != 0;
        }

        bool ascendingSort(QualifierLeaderboardSort sort) {
            return sort == QualifierLeaderboardSort::ModifiedScoreAscending ||
                   sort == QualifierLeaderboardSort::NotesMissedAscending ||
                   sort == QualifierLeaderboardSort::BadCutsAscending ||
                   sort == QualifierLeaderboardSort::MaxComboAscending ||
                   sort == QualifierLeaderboardSort::GoodCutsAscending;
        }

        SongView songView(Map map) {
            Song::requestDetails(map.gameplayParameters);
            auto details = Song::detailsFor(map.gameplayParameters);
            return SongView{.map = std::move(map), .details = std::move(details)};
        }
    }

    TournamentApp::TournamentApp(Callbacks callbacks) : _callbacks(std::move(callbacks)) {
        _snapshot = Remember(Snapshot{});
        // Details arrive from BeatSaver in the background, and covers and stats appear as they do
        Song::setDetailsListener([this, lifetime = LifetimeToken()] {
            if (!lifetime.expired()) Rebuild();
        });
    }

    TournamentApp::~TournamentApp() {
        Song::setDetailsListener(nullptr);
    }

    UnityEngine::GameObject* TournamentApp::Construct() {
        auto* pages = new Layout({
            .flexController = {.flexDirection = FlexDirection::Column},
            .flexItem = {.flexGrow = 1.0f, .flexShrink = 1.0f, .minSize = {.y = 0.0f}},
            .children = {
                BuildSaberConsentPage(),
                BuildConnectingPage(),
                BuildSignInPage(),
                BuildTournamentListPage(),
                BuildTournamentModePage(),
                BuildJoiningPage(),
                BuildTeamSelectionPage(),
                BuildRoomPage(),
                BuildQualifierListPage(),
                BuildQualifierMapsPage(),
            },
        });

        return (new Layout({
            .flexController = {
                .flexDirection = FlexDirection::Column,
                .padding = YogaFrame::All(Theme::kPadding),
                .gap = YogaVector::All(Theme::kGap),
            },
            .children = {
                BuildHeader(),
                pages,
                BuildPromptModal(),
            },
        }))->Use();
    }

    std::shared_ptr<IState<bool>> TournamentApp::IsPage(Page page) {
        return _snapshot->Map([page](Snapshot const& snapshot) { return snapshot.page == page; });
    }

    void TournamentApp::ResetSession() {
        PaperLogger.info("TournamentApp session reset");
        _navigation = Navigation{};
        Rebuild();
    }

    void TournamentApp::Navigate(std::function<void(Navigation&)> change) {
        change(_navigation);
        Rebuild();
    }

    void TournamentApp::Rebuild() {
        _snapshot->SetValue(Build());
        if (_callbacks.rebuilt) _callbacks.rebuilt(_snapshot->Value());
    }

    Snapshot TournamentApp::Build() {
        auto& client = Client::instance();
        Snapshot snapshot;
        snapshot.status = client.status();
        snapshot.connected = client.connected();
        snapshot.connecting = client.connecting();
        snapshot.signInCode = client.pairingCode();
        snapshot.prompt = client.activePrompt();
        snapshot.activeSong = client.activeSong();
        snapshot.askSaberConsent = SaberSharing::consentNeeded();
        snapshot.sharingSabers = SaberSharing::enabled();
        if (snapshot.askSaberConsent) {
            snapshot.page = Page::SaberConsent;
            return snapshot;
        }
        return client.inTournament() ? BuildInTournament(std::move(snapshot)) : BuildOutsideTournament(std::move(snapshot));
    }

    Snapshot TournamentApp::BuildOutsideTournament(Snapshot snapshot) {
        auto& client = Client::instance();
        _navigation.tournamentView = Page::Tournaments;
        snapshot.tournaments = client.state().tournaments;

        if (!snapshot.connected && !snapshot.signInCode.empty()) {
            snapshot.page = Page::SignIn;
            return snapshot;
        }

        if (snapshot.tournaments.empty()) {
            snapshot.page = snapshot.connected ? Page::Tournaments : Page::Connecting;
            return snapshot;
        }

        if (!_navigation.joiningTournamentId.empty()) {
            snapshot.page = Page::Joining;
            if (auto const* tournament = findTournament(snapshot.tournaments, _navigation.joiningTournamentId)) snapshot.tournament = *tournament;
            snapshot.joinFinished = snapshot.status != kJoiningStatus;
            return snapshot;
        }

        if (auto const* tournament = findTournament(snapshot.tournaments, _navigation.pendingTournamentId)) {
            snapshot.page = Page::TournamentMode;
            snapshot.tournament = *tournament;
            return snapshot;
        }

        _navigation.pendingTournamentId.clear();
        snapshot.page = Page::Tournaments;
        return snapshot;
    }

    Snapshot TournamentApp::BuildInTournament(Snapshot snapshot) {
        auto& client = Client::instance();
        _navigation.joiningTournamentId.clear();

        auto state = client.state();
        auto selectedId = client.selectedTournamentId();
        auto const* tournament = findTournament(state.tournaments, selectedId);
        if (!tournament) {
            snapshot.page = Page::Connecting;
            snapshot.status = "Waiting for tournament state...";
            snapshot.connecting = true;
            return snapshot;
        }
        snapshot.tournament = *tournament;
        snapshot.match = client.currentMatch();

        auto& view = _navigation.tournamentView;
        if (snapshot.match) {
            // a coordinator pulled us into a match, that always wins
            if (view != Page::Room) {
                PaperLogger.info("Showing the room because an active match exists");
                view = Page::Room;
                _navigation.selectedQualifierId.clear();
                _navigation.selectedMapId.clear();
            }
        } else if (view == Page::Tournaments) {
            view = _navigation.postJoinView;
            if (view == Page::Qualifiers && !tournament->settings.showQualifierButton) view = Page::Room;
        }
        if (view == Page::TeamSelection && !hasTeams(*tournament)) view = Page::Room;

        if (view == Page::TeamSelection || view == Page::Qualifiers) {
            snapshot.page = view;
            return snapshot;
        }

        if (view == Page::Room) {
            snapshot.page = Page::Room;
            if (auto map = client.selectedMatchMap()) {
                client.ensureMapDownloaded(*map);
                snapshot.roomSong = songView(*map);
            }
            return snapshot;
        }

        auto const* qualifier = findQualifier(*tournament, _navigation.selectedQualifierId);
        if (!qualifier) {
            PaperLogger.warn("Selected qualifier '{}' no longer exists", _navigation.selectedQualifierId);
            view = Page::Qualifiers;
            snapshot.page = Page::Qualifiers;
            return snapshot;
        }

        snapshot.page = Page::QualifierMaps;
        snapshot.qualifier = *qualifier;
        if (qualifier->qualifierMaps.empty()) return snapshot;

        auto selected = std::find_if(qualifier->qualifierMaps.begin(), qualifier->qualifierMaps.end(), [&](Map const& map) {
            return map.guid == _navigation.selectedMapId;
        });
        if (selected == qualifier->qualifierMaps.end()) {
            selected = qualifier->qualifierMaps.begin();
            _navigation.selectedMapId = selected->guid;
        }

        for (auto map : qualifier->qualifierMaps) {
            if (qualifierDisablesScoreSubmission(*qualifier)) map.gameplayParameters.disableScoresaberSubmission = true;
            auto view = songView(std::move(map));
            view.selected = view.map.guid == _navigation.selectedMapId;
            if (view.selected) snapshot.qualifierSong = view;
            snapshot.qualifierSongs.push_back(std::move(view));
        }

        auto key = qualifier->guid + ":" + selected->guid;
        auto limitedAttempts = selected->gameplayParameters.attempts > 0;
        if (_navigation.lastRequestedMapKey != key) {
            _navigation.lastRequestedMapKey = key;
            client.requestLeaderboard(selectedId, qualifier->guid, selected->guid);
            if (limitedAttempts) client.requestRemainingAttempts(selectedId, qualifier->guid, selected->guid);
        }
        snapshot.remainingAttempts = client.remainingAttempts(qualifier->guid, selected->guid);

        auto scores = client.leaderboard(qualifier->guid, selected->guid);
        auto ascending = ascendingSort(qualifier->sort);
        std::stable_sort(scores.begin(), scores.end(), [ascending](LeaderboardEntry const& left, LeaderboardEntry const& right) {
            return ascending ? left.modifiedScore < right.modifiedScore : left.modifiedScore > right.modifiedScore;
        });
        for (size_t i = 0; i < scores.size() && i < kLeaderboardRows; ++i) {
            snapshot.leaderboard.push_back(LeaderboardRow{
                .rank = int32_t(i + 1),
                .name = scores[i].username.empty() ? "Player" : scores[i].username,
                .score = scores[i].modifiedScore,
                .playing = scores[i].isPlaceholder,
            });
        }
        return snapshot;
    }

    void TournamentApp::OpenTournament(std::string const& id) {
        PaperLogger.info("Tournament opened '{}'", id);
        Navigate([id](Navigation& navigation) { navigation.pendingTournamentId = id; });
    }

    void TournamentApp::JoinTournament(bool qualifiers) {
        auto const& current = Current();
        if (!current.tournament) return;
        auto tournament = *current.tournament;
        PaperLogger.info("Joining tournament '{}' qualifiers={}", tournament.guid, qualifiers);
        Navigate([&](Navigation& navigation) {
            navigation.postJoinView = qualifiers ? Page::Qualifiers : hasTeams(tournament) ? Page::TeamSelection : Page::Room;
            navigation.joiningTournamentId = tournament.guid;
        });
        Client::instance().joinTournament(tournament.guid);
    }

    void TournamentApp::SelectTeam(Team const& team) {
        PaperLogger.info("Team selected guid='{}' name='{}'", team.guid, team.name);
        Client::instance().setLocalTeam(team.guid);
        Navigate([](Navigation& navigation) { navigation.tournamentView = Page::Room; });
    }

    void TournamentApp::OpenQualifier(QualifierEvent const& qualifier) {
        PaperLogger.info("Qualifier opened '{}'", qualifier.guid);
        for (auto const& map : qualifier.qualifierMaps) Client::instance().ensureMapDownloaded(map);
        Navigate([&](Navigation& navigation) {
            navigation.selectedQualifierId = qualifier.guid;
            navigation.selectedMapId = qualifier.qualifierMaps.empty() ? "" : qualifier.qualifierMaps.front().guid;
            navigation.lastRequestedMapKey.clear();
            navigation.tournamentView = Page::QualifierMaps;
        });
    }

    void TournamentApp::SelectQualifierMap(Map const& map) {
        PaperLogger.info("Qualifier map selected '{}'", map.guid);
        Navigate([&](Navigation& navigation) {
            navigation.selectedMapId = map.guid;
            navigation.lastRequestedMapKey.clear();
        });
    }

    void TournamentApp::PlayQualifierMap(bool practice) {
        auto const& current = Current();
        if (!current.qualifier || !current.qualifierSong || !current.tournament) return;
        auto map = current.qualifierSong->map;
        PaperLogger.info("Qualifier {} pressed map='{}'", practice ? "practice" : "play", map.guid);
        if (practice) Client::instance().practiceQualifierMap(map);
        else Client::instance().playQualifierMap(current.tournament->guid, current.qualifier->guid, map);
        Rebuild();
    }

    void TournamentApp::RespondToPrompt(std::string value) {
        auto const& current = Current();
        if (!current.prompt) return;
        Client::instance().sendPromptResponse(*current.prompt, std::move(value));
        Rebuild();
    }

    void TournamentApp::LeaveTournament() {
        auto id = Client::instance().selectedTournamentId();
        PaperLogger.info("Leaving tournament '{}'", id);
        _navigation = Navigation{};
        _navigation.pendingTournamentId = id;
        Reconnect();
    }

    void TournamentApp::AnswerSaberConsent(bool share) {
        SaberSharing::answerConsent(share);
        // Opening TournamentAssistant waits for the answer before it connects, see TournamentViewController::DidActivate
        auto& client = Client::instance();
        if (!client.connected() && !client.connecting()) client.connect();
        Rebuild();
    }

    void TournamentApp::Reconnect() {
        PaperLogger.info("Reconnect requested");
        Client::instance().disconnect();
        Client::instance().connect();
        Rebuild();
    }
}
