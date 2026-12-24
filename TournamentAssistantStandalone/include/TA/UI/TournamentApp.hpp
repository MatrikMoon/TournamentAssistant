#pragma once

#include "TA/Models.hpp"
#include "TA/Song.hpp"

#include "reactive/ReactiveComponent.hpp"
#include "reactive/layout/Layout.hpp"

#include <functional>
#include <memory>
#include <optional>
#include <string>
#include <vector>

namespace TA::UI {
    enum class Page {
        // the custom saber question, asked once before the first sign-in
        SaberConsent,
        Connecting,
        // signing in: shows the code to enter at beatkhana.com/otp
        SignIn,
        Tournaments,
        TournamentMode,
        Joining,
        TeamSelection,
        Room,
        Qualifiers,
        QualifierMaps,
    };

    struct SongView {
        Map map;
        Song::SongDetails details;
        bool selected = false;
    };

    struct LeaderboardRow {
        int32_t rank = 0;
        std::string name;
        int32_t score = 0;
        bool playing = false;
    };

    // Everything the UI shows, rebuilt from the client and the navigation state. Pages only ever read it
    struct Snapshot {
        Page page = Page::Connecting;
        std::string status;
        bool connected = false;
        bool connecting = false;
        std::string signInCode;

        std::vector<Tournament> tournaments;
        // the tournament being looked at before joining, or the one joined
        std::optional<Tournament> tournament;
        bool joinFinished = false;

        std::optional<Match> match;
        std::optional<SongView> roomSong;
        std::optional<GameplayParameters> activeSong;
        std::optional<Prompt> prompt;

        std::optional<QualifierEvent> qualifier;
        std::vector<SongView> qualifierSongs;
        std::optional<SongView> qualifierSong;
        std::vector<LeaderboardRow> leaderboard;
        int32_t remainingAttempts = -1;

        // Custom saber sharing, see TA/SaberSharing.hpp
        bool askSaberConsent = false;
        bool sharingSabers = false;
    };

    // The whole TournamentAssistant menu. One instance lives on the view controller for as long as it exists
    class TournamentApp : public reactive::ReactiveComponent {
    public:
        struct Callbacks {
            // after every rebuild, for the parts outside this component like the side panel and back button
            std::function<void(Snapshot const&)> rebuilt;
        };

        explicit TournamentApp(Callbacks callbacks);
        ~TournamentApp() override;

        // Starts over: navigation goes back to the beginning
        void ResetSession();

        // Reads the client again. Main thread only
        void Rebuild();

        Snapshot const& Current() const { return _snapshot->Value(); }

    protected:
        UnityEngine::GameObject* Construct() override;

    private:
        struct Navigation {
            Page tournamentView = Page::Tournaments;
            Page postJoinView = Page::Room;
            std::string pendingTournamentId;
            std::string joiningTournamentId;
            std::string selectedQualifierId;
            std::string selectedMapId;
            std::string lastRequestedMapKey;
        };

        Callbacks _callbacks;
        Navigation _navigation;
        std::shared_ptr<reactive::State<Snapshot>> _snapshot;

        Snapshot Build();
        Snapshot BuildOutsideTournament(Snapshot snapshot);
        Snapshot BuildInTournament(Snapshot snapshot);
        void Navigate(std::function<void(Navigation&)> change);

        // actions
        void OpenTournament(std::string const& id);
        void JoinTournament(bool qualifiers);
        void SelectTeam(Team const& team);
        void OpenQualifier(QualifierEvent const& qualifier);
        void SelectQualifierMap(Map const& map);
        void PlayQualifierMap(bool practice);
        void RespondToPrompt(std::string value);
        // TA has no leave request, so this reconnects and comes back to this tournament's page
        void LeaveTournament();
        void Reconnect();
        void AnswerSaberConsent(bool share);

        // pages, built once in Construct and bound to the snapshot
        reactive::IReactiveComponent* BuildHeader();
        reactive::IReactiveComponent* BuildSaberConsentPage();
        reactive::IReactiveComponent* BuildConnectingPage();
        reactive::IReactiveComponent* BuildSignInPage();
        reactive::IReactiveComponent* BuildTournamentListPage();
        reactive::IReactiveComponent* BuildTournamentModePage();
        reactive::IReactiveComponent* BuildJoiningPage();
        reactive::IReactiveComponent* BuildTeamSelectionPage();
        reactive::IReactiveComponent* BuildRoomPage();
        reactive::IReactiveComponent* BuildQualifierListPage();
        reactive::IReactiveComponent* BuildQualifierMapsPage();
        reactive::IReactiveComponent* BuildPromptModal();

        std::shared_ptr<reactive::IState<bool>> IsPage(Page page);
    };
}
