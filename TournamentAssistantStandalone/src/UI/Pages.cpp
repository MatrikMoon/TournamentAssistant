// The pages of TournamentApp. Every page is built once and bound to the snapshot, so a rebuild only updates what changed
#include "TA/UI/TournamentApp.hpp"

#include "TA/SaberSharing.hpp"
#include "TA/UI/Format.hpp"
#include "TA/UI/ImageCache.hpp"
#include "TA/UI/Theme.hpp"
#include "TA/UI/Widgets.hpp"

#include "TMPro/FontStyles.hpp"
#include "TMPro/TextAlignmentOptions.hpp"
#include "UnityEngine/RectTransform.hpp"
#include "UnityEngine/Vector3.hpp"

#include "reactive/beatsaber/GameResources.hpp"
#include "reactive/beatsaber/ScrollArea.hpp"
#include "reactive/beatsaber/Scrollbar.hpp"
#include "reactive/components/Repeater.hpp"

using namespace reactive;
using namespace reactive::beatsaber;

namespace TA::UI {
    namespace {
        constexpr float kListImage = 8.0f;
        constexpr float kScrollbarWidth = 3.0f;

        // Fills the space it's given and never grows past it, so long content scrolls or clips instead of spilling out
        FlexItemProps fill() {
            return {.flexGrow = 1.0f, .flexShrink = 1.0f, .minSize = {.x = 0.0f, .y = 0.0f}};
        }

        Text* text(LabelProps props) { return new Text(std::move(props)); }

        LabelProps centered(LabelProps props) {
            props.alignment = TMPro::TextAlignmentOptions::Center;
            return props;
        }

        Layout* column(std::vector<IReactiveComponent*> children, FlexControllerProps controller = {}, FlexItemProps item = {}) {
            controller.flexDirection = FlexDirection::Column;
            return new Layout({.flexController = controller, .flexItem = item, .children = std::move(children)});
        }

        Layout* row(std::vector<IReactiveComponent*> children, FlexControllerProps controller = {}, FlexItemProps item = {}) {
            controller.flexDirection = FlexDirection::Row;
            if (!controller.alignItems) controller.alignItems = Align::Center;
            return new Layout({.flexController = controller, .flexItem = item, .children = std::move(children)});
        }

        // One page of the app, shown while visible says so
        Layout* page(StateBinding<bool> visible, std::vector<IReactiveComponent*> children, bool center = false) {
            FlexControllerProps controller{
                .flexDirection = FlexDirection::Column,
                .gap = YogaVector::All(Theme::kGap),
            };
            if (center) {
                controller.justifyContent = Justify::Center;
                controller.alignItems = Align::Center;
            }
            return new Layout({.flexController = controller, .flexItem = fill(), .sEnabled = std::move(visible), .children = std::move(children)});
        }

        // A right-pointing chevron for list rows that open something
        IReactiveComponent* chevron() {
            auto* arrow = new Image({
                .flexItem = {.size = {.x = 2.6f, .y = 2.6f}, .flexShrink = 0.0f},
                .sprite = ArrowIcon(),
                .color = Theme::kTextMuted,
                .preserveAspect = true,
            });
            arrow->ContentTransform()->set_localEulerAngles(UnityEngine::Vector3{0.0f, 0.0f, 90.0f});
            return arrow;
        }

        // A scrolling column of cells, one per item. Cells are reused when the items change
        template <class T>
        IReactiveComponent* scrollList(StateBinding<std::vector<T>> items, std::function<IReactiveComponent*(std::shared_ptr<CellContext<T>>)> cell, float gap = 1.0f) {
            auto context = std::make_shared<components::ScrollContext>();
            auto* repeater = new Repeater<T>({
                .flexController = {
                    .flexDirection = FlexDirection::Column,
                    .gap = YogaVector::All(gap),
                    .constrainVertical = false,
                },
                .constructCell = std::move(cell),
                .sItems = std::move(items),
            });
            return row({
                new beatsaber::ScrollArea({
                    .flexItem = fill(),
                    .scrollContext = context,
                    .scrollContent = repeater,
                }),
                new Scrollbar({
                    .flexItem = {.size = {.x = kScrollbarWidth}, .flexShrink = 0.0f},
                    .scrollContext = context,
                    .hideIfNothingToScroll = true,
                }),
            }, {.alignItems = Align::Stretch, .gap = YogaVector::All(1.0f)}, fill());
        }

        // A clickable list row: image, a name with a caption under it, and a chevron
        template <class T>
        IReactiveComponent* listRow(std::shared_ptr<CellContext<T>> context, std::function<void(T const&)> onClick,
                                    std::function<std::string(T const&)> image, std::function<std::string(T const&)> name,
                                    std::function<std::string(T const&)> caption) {
            return new Card({
                .flexController = {
                    .flexDirection = FlexDirection::Row,
                    .alignItems = Align::Center,
                    .padding = YogaFrame::Symmetric(1.5f, 2.0f),
                    .gap = YogaVector::All(2.0f),
                },
                .children = {
                    new RemoteImage({
                        .flexItem = {.size = {.x = kListImage, .y = kListImage}, .flexShrink = 0.0f},
                        .sUrl = context->Map([image](CellContext<T> const& cell) { return image(cell.Item()); }),
                    }),
                    column({
                        text(Style::SingleLine({.sText = context->Map([name](CellContext<T> const& cell) { return name(cell.Item()); })})),
                        text(Style::SingleLine({
                            .sText = context->Map([caption](CellContext<T> const& cell) { return caption(cell.Item()); }),
                            .fontSize = Theme::kCaptionSize,
                            .color = Theme::kTextMuted,
                        })),
                    }, {.justifyContent = Justify::Center, .gap = YogaVector::All(0.4f)}, fill()),
                    chevron(),
                },
                .onClick = [context, onClick] {
                    if (context->HasItem()) onClick(context->Item());
                },
            });
        }

        // A scrim over everything with a dialog in the middle. Blocks clicks to the page under it
        IReactiveComponent* modal(StateBinding<bool> visible, std::vector<IReactiveComponent*> children) {
            return new Background({
                .flexController = {
                    .flexDirection = FlexDirection::Column,
                    .justifyContent = Justify::Center,
                    .alignItems = Align::Center,
                },
                .flexItem = {.position = YogaFrame::All(0.0f), .positionType = PositionType::Absolute},
                .sEnabled = std::move(visible),
                .children = {
                    new Card({
                        .flexController = {
                            .flexDirection = FlexDirection::Column,
                            .alignItems = Align::Stretch,
                            .padding = YogaFrame::All(4.0f),
                            .gap = YogaVector::All(2.5f),
                        },
                        .flexItem = {.size = {.x = 96.0f}, .flexShrink = 1.0f, .maxSize = {.x = 90_pct, .y = 90_pct}},
                        .children = std::move(children),
                        .color = Theme::kModal,
                    }),
                },
                .sprite = RoundedSprite(),
                .color = Theme::kScrim,
                .pixelsPerUnit = 10.0f,
                .raycastTarget = true,
            });
        }

        std::string tournamentImage(Tournament const& tournament) {
            return ImageCache::TournamentFileUrl(tournament.settings.tournamentImage);
        }

        std::string attemptsText(Snapshot const& snapshot) {
            if (!snapshot.qualifierSong) return "";
            auto allowed = snapshot.qualifierSong->map.gameplayParameters.attempts;
            if (allowed <= 0) return "Unlimited attempts";
            if (snapshot.remainingAttempts < 0) return "Checking attempts...";
            return std::to_string(snapshot.remainingAttempts) + " of " + Format::plural(size_t(allowed), "attempt", "attempts") + " left";
        }

        bool canPlayQualifier(Snapshot const& snapshot) {
            if (!snapshot.qualifierSong) return false;
            auto allowed = snapshot.qualifierSong->map.gameplayParameters.attempts;
            return allowed <= 0 || snapshot.remainingAttempts > 0;
        }

        constexpr UnityEngine::Color kSaberWarningColor{1.0f, 0.18f, 0.18f, 1.0f};

        // The big red reminder that the player's sabers will be shared, shown while the Share Custom Sabers modifier is on
        IReactiveComponent* saberWarning(StateBinding<bool> visible, float size) {
            return text(centered(Style::Body({
                .flexItem = {.flexShrink = 0.0f},
                .sEnabled = std::move(visible),
                .text = SaberSharing::kWarningText,
                .fontSize = size,
                .fontStyle = TMPro::FontStyles::Bold,
                .color = kSaberWarningColor,
            })));
        }

        // Pages showing a song have the warning above its name instead of under the header
        bool showsSongCard(Snapshot const& s) {
            return (s.page == Page::Room && s.roomSong.has_value()) || (s.page == Page::QualifierMaps && s.qualifierSong.has_value());
        }

        // Cover, name, artist, mapper, difficulty and stats of one song
        IReactiveComponent* songCard(std::shared_ptr<IState<SongView>> song, bool compact, StateBinding<bool> warning) {
            auto details = [song](auto fn) {
                return song->Map([fn](SongView const& view) { return fn(view.map.gameplayParameters, view.details); });
            };
            auto cover = compact ? 15.0f : 22.0f;

            return new Card({
                .flexController = {
                    .flexDirection = FlexDirection::Row,
                    .alignItems = Align::Center,
                    .padding = YogaFrame::All(compact ? 1.8f : 2.5f),
                    .gap = YogaVector::All(compact ? 2.0f : 3.0f),
                },
                .flexItem = {.flexShrink = 0.0f},
                .children = {
                    new RemoteImage({
                        .flexItem = {.size = {.x = cover, .y = cover}, .flexShrink = 0.0f},
                        .sUrl = details([](GameplayParameters const&, Song::SongDetails const& info) { return info.coverUrl; }),
                    }),
                    column({
                        saberWarning(std::move(warning), compact ? Theme::kBodySize : Theme::kBodySize + 0.4f),
                        text(Style::SingleLine({
                            .sText = details([](GameplayParameters const& parameters, Song::SongDetails const& info) { return Format::songName(parameters, info); }),
                            .fontSize = compact ? Theme::kBodySize + 0.6f : Theme::kHeadingSize,
                        })),
                        text(Style::SingleLine({
                            .sEnabled = details([](GameplayParameters const&, Song::SongDetails const& info) { return !info.songAuthor.empty(); }),
                            .sText = details([](GameplayParameters const&, Song::SongDetails const& info) { return info.songAuthor; }),
                            .fontSize = Theme::kCaptionSize,
                            .color = Theme::kTextSecondary,
                        })),
                        text(Style::SingleLine({
                            .sEnabled = details([](GameplayParameters const&, Song::SongDetails const& info) { return !info.mapper.empty(); }),
                            .sText = details([](GameplayParameters const&, Song::SongDetails const& info) { return "Mapped by " + info.mapper; }),
                            .fontSize = Theme::kCaptionSize,
                            .color = Theme::kTextMuted,
                        })),
                        row({
                            Pill(StateBinding<std::string>(details([](GameplayParameters const& parameters, Song::SongDetails const&) { return Format::beatmapLabel(parameters); })), Theme::kAccent),
                        }, {.flexWrap = Wrap::Wrap, .gap = YogaVector::All(1.0f)}, {.margin = {.top = 0.6f}}),
                        text(Style::Caption({
                            .sText = details([](GameplayParameters const& parameters, Song::SongDetails const& info) { return Format::songStats(parameters, info); }),
                        })),
                        text(Style::Caption({
                            .sEnabled = details([](GameplayParameters const&, Song::SongDetails const& info) { return info.loaded; }),
                            .sText = details([](GameplayParameters const&, Song::SongDetails const& info) { return Format::objectStats(info); }),
                        })),
                        text(Style::Caption({
                            .sEnabled = details([](GameplayParameters const&, Song::SongDetails const& info) { return !info.loaded; }),
                            .text = "Loading song details...",
                        })),
                    }, {.gap = YogaVector::All(0.5f)}, fill()),
                },
            });
        }

        // "Modifiers    Faster Song, No Fail" style row of the room's settings card
        IReactiveComponent* settingRow(std::string label, StateBinding<std::string> value) {
            return row({
                text(Style::Caption({
                    .flexItem = {.size = {.x = 24.0f}, .flexShrink = 0.0f},
                    .text = std::move(label),
                    .enableWrapping = false,
                })),
                text(Style::Body({.flexItem = fill(), .sText = std::move(value), .color = Theme::kText})),
            }, {.alignItems = Align::FlexStart, .gap = YogaVector::All(2.0f)});
        }
    }

    IReactiveComponent* TournamentApp::BuildHeader() {
        // Nothing has connected yet while the saber question is up, so no connection state is shown with it
        auto connectedOnly = _snapshot->Map([](Snapshot const& s) { return s.page != Page::SaberConsent && s.connected; });
        auto connectingOnly = _snapshot->Map([](Snapshot const& s) { return s.page != Page::SaberConsent && !s.connected && s.connecting; });
        auto offline = _snapshot->Map([](Snapshot const& s) { return s.page != Page::SaberConsent && !s.connected && !s.connecting; });

        auto headerWarning = _snapshot->Map([](Snapshot const& s) { return s.sharingSabers && !showsSongCard(s); });

        return column({row({
            column({
                text(Style::Title({.text = "TournamentAssistant"})),
                text(Style::SingleLine({
                    .sText = _snapshot->Map([](Snapshot const& s) -> std::string {
                        auto inTournament = s.page == Page::TeamSelection || s.page == Page::Room || s.page == Page::Qualifiers || s.page == Page::QualifierMaps;
                        if (inTournament && s.tournament) return Format::tournamentName(*s.tournament);
                        if (s.page == Page::SaberConsent) return "";
                        return s.status;
                    }),
                    .fontSize = Theme::kCaptionSize,
                    .color = Theme::kTextSecondary,
                })),
            }, {.gap = YogaVector::All(0.3f)}, fill()),
            Pill("Online", Theme::kSuccess, connectedOnly),
            Pill("Connecting", Theme::kWarning, connectingOnly),
            Pill("Offline", Theme::kDanger, offline),
        }, {.gap = YogaVector::All(Theme::kGap)}, {.flexShrink = 0.0f}),
            saberWarning(headerWarning, Theme::kHeadingSize - 0.4f),
        }, {.gap = YogaVector::All(0.8f)}, {.flexShrink = 0.0f});
    }

    IReactiveComponent* TournamentApp::BuildConnectingPage() {
        return page(IsPage(Page::Connecting), {
            Spinner(_snapshot->Map([](Snapshot const& s) { return s.connecting; })),
            text(centered(Style::Heading({
                .sText = _snapshot->Map([](Snapshot const& s) -> std::string {
                    if (s.connecting) return "Connecting to TournamentAssistant";
                    if (s.connected) return "No tournaments yet";
                    return "Not connected";
                }),
            }))),
            text(centered(Style::Body({.sText = _snapshot->Map([](Snapshot const& s) { return s.status; })}))),
            Button("Reconnect", [this] { Reconnect(); }, {
                .width = 28.0f,
                .primary = true,
                .visible = _snapshot->Map([](Snapshot const& s) { return !s.connected && !s.connecting; }),
            }),
        }, true);
    }

    IReactiveComponent* TournamentApp::BuildSignInPage() {
        // the code as ABC - 123, one small box per character
        auto box = [this](size_t index) -> IReactiveComponent* {
            return new Card({
                .flexController = {
                    .flexDirection = FlexDirection::Column,
                    .justifyContent = Justify::Center,
                    .alignItems = Align::Center,
                },
                .flexItem = {.size = {.x = 8.0f, .y = 10.0f}, .flexShrink = 0.0f},
                .children = {
                    text(centered({
                        .sText = _snapshot->Map([index](Snapshot const& s) {
                            return index < s.signInCode.size() ? std::string(1, s.signInCode[index]) : std::string();
                        }),
                        .fontSize = Theme::kTitleSize,
                        .enableWrapping = false,
                        .color = Theme::kText,
                    })),
                },
                .color = Theme::WithAlpha(Theme::kAccent, 0.18f),
            });
        };

        return page(IsPage(Page::SignIn), {
            text(centered(Style::Heading({.text = "Sign in with BeatKhana"}))),
            text(centered(Style::Body({.text = "Go to beatkhana.com/otp and enter this code"}))),
            row({
                box(0),
                box(1),
                box(2),
                text(centered(Style::Heading({.flexItem = {.margin = YogaFrame::Symmetric(0.0f, 1.0f)}, .text = "-", .enableWrapping = false}))),
                box(3),
                box(4),
                box(5),
            }, {.justifyContent = Justify::Center, .gap = YogaVector::All(1.2f)}, {.flexShrink = 0.0f, .margin = YogaFrame::Symmetric(2.0f, 0.0f)}),
            row({
                Spinner({}, 3.5f),
                text(Style::Caption({.text = "Waiting for the code to be entered...", .enableWrapping = false})),
            }, {.justifyContent = Justify::Center, .gap = YogaVector::All(1.5f)}, {.flexShrink = 0.0f}),
            text(centered(Style::Caption({
                .text = "You need a BeatKhana account with ScoreSaber or BeatLeader linked. You only have to do this once a year.",
            }))),
        }, true);
    }

    IReactiveComponent* TournamentApp::BuildTournamentListPage() {
        auto tournaments = _snapshot->Map([](Snapshot const& s) { return s.tournaments; });

        return page(IsPage(Page::Tournaments), {
            row({
                text(Style::Heading({.flexItem = fill(), .text = "Tournaments", .enableWrapping = false})),
                Pill(StateBinding<std::string>(_snapshot->Map([](Snapshot const& s) { return Format::plural(s.tournaments.size(), "tournament", "tournaments"); })), Theme::kAccent),
            }, {.gap = YogaVector::All(Theme::kGap)}, {.flexShrink = 0.0f}),
            text(Style::Body({
                .sEnabled = _snapshot->Map([](Snapshot const& s) { return s.tournaments.empty(); }),
                .text = "There are no tournaments on this server right now.",
            })),
            scrollList<Tournament>(tournaments, [this](std::shared_ptr<CellContext<Tournament>> context) {
                return listRow<Tournament>(
                    context,
                    [this](Tournament const& tournament) { OpenTournament(tournament.guid); },
                    tournamentImage,
                    [](Tournament const& tournament) { return Format::tournamentName(tournament); },
                    [](Tournament const& tournament) { return Format::tournamentSubtitle(tournament); });
            }),
        });
    }

    IReactiveComponent* TournamentApp::BuildTournamentModePage() {
        auto tournament = _snapshot->Map([](Snapshot const& s) { return s.tournament.value_or(Tournament{}); });
        auto showJoin = tournament->Map([](Tournament const& t) { return t.settings.showTournamentButton; });
        auto showQualifiers = tournament->Map([](Tournament const& t) { return t.settings.showQualifierButton; });

        return page(IsPage(Page::TournamentMode), {
            new Card({
                .flexController = {
                    .flexDirection = FlexDirection::Column,
                    .alignItems = Align::Center,
                    .padding = YogaFrame::All(4.0f),
                    .gap = YogaVector::All(1.8f),
                },
                .flexItem = {.size = {.x = 92.0f}, .flexShrink = 1.0f, .maxSize = {.x = 100_pct, .y = 100_pct}},
                .children = {
                    new RemoteImage({
                        .flexItem = {.size = {.x = 18.0f, .y = 18.0f}, .flexShrink = 0.0f},
                        .sUrl = tournament->Map(tournamentImage),
                    }),
                    text(centered(Style::Heading({
                        .flexItem = {.alignSelf = Align::Stretch},
                        .sText = tournament->Map([](Tournament const& t) { return Format::tournamentName(t); }),
                    }))),
                    text(centered(Style::Caption({
                        .flexItem = {.alignSelf = Align::Stretch},
                        .sText = tournament->Map([](Tournament const& t) { return Format::tournamentSubtitle(t); }),
                    }))),
                    row({
                        Pill(StateBinding<std::string>(tournament->Map([](Tournament const& t) { return Format::plural(t.users.size(), "player", "players"); })), Theme::kAccent),
                        Pill(StateBinding<std::string>(tournament->Map([](Tournament const& t) { return Format::plural(t.matches.size(), "match", "matches"); })), Theme::kTextSecondary),
                        Pill(StateBinding<std::string>(tournament->Map([](Tournament const& t) { return Format::plural(t.qualifiers.size(), "qualifier", "qualifiers"); })), Theme::kWarning, showQualifiers),
                    }, {.justifyContent = Justify::Center, .flexWrap = Wrap::Wrap, .gap = YogaVector::All(1.0f)}),
                    text(centered(Style::Body({
                        .flexItem = {.alignSelf = Align::Stretch},
                        .sEnabled = tournament->Map([](Tournament const& t) { return !t.settings.showTournamentButton && !t.settings.showQualifierButton; }),
                        .text = "This tournament isn't open to players right now.",
                    }))),
                    row({
                        Button("Back", [this] { Navigate([](Navigation& navigation) { navigation.pendingTournamentId.clear(); }); }, {.width = 20.0f}),
                        Button("Qualifiers", [this] { JoinTournament(true); }, {.width = 26.0f, .visible = showQualifiers}),
                        Button("Join", [this] { JoinTournament(false); }, {.width = 26.0f, .primary = true, .visible = showJoin}),
                    }, {.justifyContent = Justify::Center, .flexWrap = Wrap::Wrap, .gap = YogaVector::All(Theme::kGap)}, {.margin = {.top = 1.0f}}),
                },
            }),
        }, true);
    }

    IReactiveComponent* TournamentApp::BuildJoiningPage() {
        auto finished = _snapshot->Map([](Snapshot const& s) { return s.joinFinished; });

        return page(IsPage(Page::Joining), {
            Spinner(_snapshot->Map([](Snapshot const& s) { return !s.joinFinished; })),
            text(centered(Style::Heading({
                .sText = _snapshot->Map([](Snapshot const& s) -> std::string {
                    auto name = s.tournament ? Format::tournamentName(*s.tournament) : std::string("the tournament");
                    return s.joinFinished ? "Couldn't join " + name : "Joining " + name;
                }),
            }))),
            text(centered(Style::Body({.sText = _snapshot->Map([](Snapshot const& s) { return s.status; })}))),
            Button("Back", [this] { Navigate([](Navigation& navigation) { navigation.joiningTournamentId.clear(); }); }, {.width = 22.0f, .visible = finished}),
        }, true);
    }

    IReactiveComponent* TournamentApp::BuildTeamSelectionPage() {
        auto teams = _snapshot->Map([](Snapshot const& s) { return s.tournament ? s.tournament->settings.teams : std::vector<Team>{}; });

        return page(IsPage(Page::TeamSelection), {
            row({
                Button("Leave", [this] { LeaveTournament(); }, {.width = 20.0f}),
                column({
                    text(Style::Heading({.text = "Choose your team", .enableWrapping = false})),
                    text(Style::SingleLine({.text = "Your coordinator will see you under this team", .fontSize = Theme::kCaptionSize, .color = Theme::kTextMuted})),
                }, {.gap = YogaVector::All(0.3f)}, fill()),
            }, {.gap = YogaVector::All(2.5f)}, {.flexShrink = 0.0f}),
            scrollList<Team>(teams, [this](std::shared_ptr<CellContext<Team>> context) {
                return listRow<Team>(
                    context,
                    [this](Team const& team) { SelectTeam(team); },
                    [](Team const& team) { return ImageCache::TournamentFileUrl(team.image); },
                    [](Team const& team) { return Format::teamName(team); },
                    [](Team const&) { return std::string("Join this team"); });
            }),
        });
    }

    IReactiveComponent* TournamentApp::BuildRoomPage() {
        auto hasSong = _snapshot->Map([](Snapshot const& s) { return s.roomSong.has_value(); });
        auto noSong = _snapshot->Map([](Snapshot const& s) { return !s.roomSong.has_value(); });
        auto song = _snapshot->Map([](Snapshot const& s) { return s.roomSong.value_or(SongView{}); });
        auto parameters = [song](auto fn) {
            return StateBinding<std::string>(song->Map([fn](SongView const& view) { return fn(view.map.gameplayParameters); }));
        };

        auto waiting = column({
            Spinner({}, 6.0f),
            text(centered(Style::Heading({
                .sText = _snapshot->Map([](Snapshot const& s) -> std::string {
                    return s.match ? "Waiting for the coordinator to pick a song" : "Waiting for the coordinator";
                }),
            }))),
            text(centered(Style::Body({
                .sText = _snapshot->Map([](Snapshot const& s) -> std::string {
                    return s.match ? "You're in a match. The song appears here once it's chosen."
                                   : "Stay here. You'll be added to a match when it's your turn.";
                }),
            }))),
        }, {.justifyContent = Justify::Center, .alignItems = Align::Center, .gap = YogaVector::All(Theme::kGap)}, fill());
        auto* waitingHolder = new Layout({
            .flexController = {.flexDirection = FlexDirection::Column},
            .flexItem = fill(),
            .sEnabled = noSong,
            .children = {waiting},
        });

        auto* songView = column({
            row({
                text(Style::Heading({.flexItem = fill(), .text = "Up next", .enableWrapping = false})),
                Pill("Loading song", Theme::kWarning, _snapshot->Map([](Snapshot const& s) { return s.activeSong.has_value(); })),
            }, {.gap = YogaVector::All(Theme::kGap)}, {.flexShrink = 0.0f}),
            songCard(song, false, _snapshot->Map([](Snapshot const& s) { return s.sharingSabers; })),
            new Card({
                .flexController = {
                    .flexDirection = FlexDirection::Column,
                    .padding = YogaFrame::All(2.5f),
                    .gap = YogaVector::All(1.2f),
                },
                .flexItem = {.flexShrink = 1.0f, .minSize = {.y = 0.0f}},
                .children = {
                    settingRow("Modifiers", parameters([](GameplayParameters const& p) { return Format::modifiers(p); })),
                    settingRow("Player options", parameters([](GameplayParameters const& p) { return Format::playerOptions(p); })),
                    settingRow("Pause", parameters([](GameplayParameters const& p) { return Format::pause(p); })),
                },
            }),
        }, {.gap = YogaVector::All(Theme::kGap)}, fill());

        auto* songHolder = new Layout({
            .flexController = {.flexDirection = FlexDirection::Column},
            .flexItem = fill(),
            .sEnabled = hasSong,
            .children = {songView},
        });

        return page(IsPage(Page::Room), {waitingHolder, songHolder});
    }

    IReactiveComponent* TournamentApp::BuildQualifierListPage() {
        auto qualifiers = _snapshot->Map([](Snapshot const& s) { return s.tournament ? s.tournament->qualifiers : std::vector<QualifierEvent>{}; });

        return page(IsPage(Page::Qualifiers), {
            row({
                Button("Leave", [this] { LeaveTournament(); }, {.width = 20.0f}),
                text(Style::Heading({.flexItem = fill(), .text = "Qualifiers", .enableWrapping = false})),
                Pill(StateBinding<std::string>(qualifiers->Map([](std::vector<QualifierEvent> const& items) { return Format::plural(items.size(), "qualifier", "qualifiers"); })), Theme::kAccent),
            }, {.gap = YogaVector::All(2.5f)}, {.flexShrink = 0.0f}),
            text(Style::Body({
                .sEnabled = qualifiers->Map([](std::vector<QualifierEvent> const& items) { return items.empty(); }),
                .text = "This tournament has no qualifiers yet.",
            })),
            scrollList<QualifierEvent>(qualifiers, [this](std::shared_ptr<CellContext<QualifierEvent>> context) {
                return listRow<QualifierEvent>(
                    context,
                    [this](QualifierEvent const& qualifier) { OpenQualifier(qualifier); },
                    [](QualifierEvent const& qualifier) { return ImageCache::TournamentFileUrl(qualifier.image); },
                    [](QualifierEvent const& qualifier) { return Format::qualifierName(qualifier); },
                    [](QualifierEvent const& qualifier) { return Format::plural(qualifier.qualifierMaps.size(), "map", "maps"); });
            }),
        });
    }

    IReactiveComponent* TournamentApp::BuildQualifierMapsPage() {
        auto songs = _snapshot->Map([](Snapshot const& s) { return s.qualifierSongs; });
        auto selected = _snapshot->Map([](Snapshot const& s) { return s.qualifierSong.value_or(SongView{}); });
        auto leaderboard = _snapshot->Map([](Snapshot const& s) { return s.leaderboard; });
        auto hasMaps = _snapshot->Map([](Snapshot const& s) { return !s.qualifierSongs.empty(); });
        auto noMaps = _snapshot->Map([](Snapshot const& s) { return s.qualifierSongs.empty(); });

        auto* mapList = column({
            text(Style::Caption({.text = "Maps", .enableWrapping = false})),
            scrollList<SongView>(songs, [this](std::shared_ptr<CellContext<SongView>> context) {
                auto value = [context](auto fn) {
                    return context->Map([fn](CellContext<SongView> const& cell) { return fn(cell.Item()); });
                };
                return new Card({
                    .flexController = {
                        .flexDirection = FlexDirection::Row,
                        .alignItems = Align::Center,
                        .padding = YogaFrame::Symmetric(1.2f, 1.5f),
                        .gap = YogaVector::All(1.5f),
                    },
                    .children = {
                        new RemoteImage({
                            .flexItem = {.size = {.x = 7.0f, .y = 7.0f}, .flexShrink = 0.0f},
                            .sUrl = value([](SongView const& view) { return view.details.coverUrl; }),
                        }),
                        column({
                            text(Style::SingleLine({
                                .sText = value([](SongView const& view) { return Format::songName(view.map.gameplayParameters, view.details); }),
                                .fontSize = Theme::kCaptionSize + 0.2f,
                            })),
                            text(Style::SingleLine({
                                .sText = value([](SongView const& view) { return Format::beatmapLabel(view.map.gameplayParameters); }),
                                .fontSize = Theme::kSmallSize,
                                .color = Theme::kTextMuted,
                            })),
                        }, {.justifyContent = Justify::Center, .gap = YogaVector::All(0.3f)}, fill()),
                    },
                    .onClick = [this, context] {
                        if (context->HasItem()) SelectQualifierMap(context->Item().map);
                    },
                    .sSelected = value([](SongView const& view) { return view.selected; }),
                });
            }, 0.8f),
        }, {.gap = YogaVector::All(1.0f)}, {.flexBasis = 32_pct, .flexGrow = 0.0f, .flexShrink = 0.0f, .minSize = {.y = 0.0f}});

        auto* details = column({
            songCard(selected, true, _snapshot->Map([](Snapshot const& s) { return s.sharingSabers; })),
            text(Style::Body({.sText = _snapshot->Map(attemptsText)})),
            row({
                Button("Practice", [this] { PlayQualifierMap(true); }, {.width = 24.0f}),
                Button("Play", [this] { PlayQualifierMap(false); }, {
                    .width = 24.0f,
                    .primary = true,
                    .interactable = _snapshot->Map(canPlayQualifier),
                }),
            }, {.flexWrap = Wrap::Wrap, .gap = YogaVector::All(Theme::kGap)}),
            text(Style::Caption({
                .sEnabled = _snapshot->Map([](Snapshot const& s) {
                    return s.qualifierSong && s.qualifierSong->map.gameplayParameters.disableScoresaberSubmission;
                }),
                .text = "Score submission to leaderboards is turned off for this qualifier.",
            })),
        }, {.gap = YogaVector::All(Theme::kGap)}, fill());

        auto* scores = new Card({
            .flexController = {
                .flexDirection = FlexDirection::Column,
                .padding = YogaFrame::All(1.8f),
                .gap = YogaVector::All(1.0f),
            },
            .flexItem = {.flexGrow = 0.0f, .flexShrink = 0.0f, .flexBasis = 30_pct, .minSize = {.y = 0.0f}},
            .children = {
                text(Style::Caption({.text = "Leaderboard", .enableWrapping = false})),
                text(Style::Caption({
                    .sEnabled = leaderboard->Map([](std::vector<LeaderboardRow> const& rows) { return rows.empty(); }),
                    .text = "No scores yet. Be the first!",
                })),
                scrollList<LeaderboardRow>(leaderboard, [](std::shared_ptr<CellContext<LeaderboardRow>> context) {
                    auto value = [context](auto fn) {
                        return context->Map([fn](CellContext<LeaderboardRow> const& cell) { return fn(cell.Item()); });
                    };
                    return row({
                        text(Style::SingleLine({
                            .flexItem = {.size = {.x = 4.5f}, .flexShrink = 0.0f},
                            .sText = value([](LeaderboardRow const& entry) { return std::to_string(entry.rank); }),
                            .fontSize = Theme::kCaptionSize,
                            .color = Theme::kTextMuted,
                        })),
                        text(Style::SingleLine({
                            .flexItem = fill(),
                            .sText = value([](LeaderboardRow const& entry) { return entry.name; }),
                            .fontSize = Theme::kCaptionSize,
                            .sColor = value([](LeaderboardRow const& entry) { return entry.playing ? Theme::kAccent : Theme::kText; }),
                        })),
                        text(Style::SingleLine({
                            .flexItem = {.flexShrink = 0.0f},
                            .sText = value([](LeaderboardRow const& entry) { return Format::score(entry.score); }),
                            .fontSize = Theme::kCaptionSize,
                            .alignment = TMPro::TextAlignmentOptions::Right,
                            .color = Theme::kTextSecondary,
                        })),
                    }, {.gap = YogaVector::All(1.0f)});
                }, 0.6f),
            },
        });

        return page(IsPage(Page::QualifierMaps), {
            row({
                Button("Back", [this] { Navigate([](Navigation& navigation) { navigation.tournamentView = Page::Qualifiers; }); }, {.width = 20.0f}),
                text(Style::Heading({
                    .flexItem = fill(),
                    .sText = _snapshot->Map([](Snapshot const& s) { return s.qualifier ? Format::qualifierName(*s.qualifier) : std::string(); }),
                    .enableWrapping = false,
                    .overflow = TMPro::TextOverflowModes::Ellipsis,
                })),
            }, {.gap = YogaVector::All(2.5f)}, {.flexShrink = 0.0f}),
            text(Style::Body({.sEnabled = noMaps, .text = "This qualifier has no maps yet."})),
            new Layout({
                .flexController = {.flexDirection = FlexDirection::Row, .alignItems = Align::Stretch, .gap = YogaVector::All(2.0f)},
                .flexItem = fill(),
                .sEnabled = hasMaps,
                .children = {mapList, details, scores},
            }),
        });
    }

    IReactiveComponent* TournamentApp::BuildPromptModal() {
        auto prompt = _snapshot->Map([](Snapshot const& s) { return s.prompt.value_or(Prompt{}); });
        auto options = prompt->Map([](Prompt const& p) { return p.options; });

        return modal(_snapshot->Map([](Snapshot const& s) { return s.prompt.has_value(); }), {
            text(centered(Style::Heading({
                .sEnabled = prompt->Map([](Prompt const& p) { return !p.title.empty(); }),
                .sText = prompt->Map([](Prompt const& p) { return p.title; }),
            }))),
            text(centered(Style::Body({
                .sEnabled = prompt->Map([](Prompt const& p) { return !p.text.empty(); }),
                .sText = prompt->Map([](Prompt const& p) { return p.text; }),
                .color = Theme::kText,
            }))),
            new Repeater<PromptOption>({
                .flexController = {
                    .flexDirection = FlexDirection::Row,
                    .justifyContent = Justify::Center,
                    .flexWrap = Wrap::Wrap,
                    .gap = YogaVector::All(Theme::kGap),
                },
                .constructCell = [this](std::shared_ptr<CellContext<PromptOption>> context) -> IReactiveComponent* {
                    return new BsTextButton({
                        .flexItem = {.size = {.y = Theme::kButtonHeight}, .flexShrink = 0.0f, .minSize = {.x = 22.0f}},
                        .onClick = [this, context] {
                            if (context->HasItem()) RespondToPrompt(context->Item().value);
                        },
                        .colors = Theme::PrimaryButtonColors(),
                        .sText = context->Map([](CellContext<PromptOption> const& cell) { return cell.Item().label; }),
                        .fontSize = 3.4f,
                    });
                },
                .sItems = options,
            }),
            new Layout({
                .flexController = {.flexDirection = FlexDirection::Row, .justifyContent = Justify::Center},
                .sEnabled = prompt->Map([](Prompt const& p) { return p.canClose; }),
                .children = {Button("Close", [this] { RespondToPrompt(""); }, {.width = 22.0f})},
            }),
        });
    }
    // Asked once per version, before anything else can be done. There's no way to close it without answering
    IReactiveComponent* TournamentApp::BuildSaberConsentPage() {
        return page(IsPage(Page::SaberConsent), {
            text(centered(Style::Heading({.text = "Custom sabers", .color = kSaberWarningColor}))),
            text(centered(Style::Body({.text = SaberSharing::kConsentQuestion, .fontSize = Theme::kHeadingSize - 0.6f, .color = Theme::kText}))),
            text(centered(Style::Body({.text = SaberSharing::kConsentDetails}))),
            row({
                Button("Yes, share my sabers", [this] { AnswerSaberConsent(true); }, {.width = 36.0f, .primary = true}),
                Button("No, keep them private", [this] { AnswerSaberConsent(false); }, {.width = 36.0f}),
            }, {.justifyContent = Justify::Center, .gap = YogaVector::All(Theme::kGap)}),
        }, true);
    }
}
