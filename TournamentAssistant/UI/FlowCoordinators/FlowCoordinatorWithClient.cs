using BeatSaberMarkupLanguage;
using BS_Utils.Gameplay;
using HMUI;
using IPA.Utilities.Async;
using System;
using System.Threading.Tasks;
using TournamentAssistant.Behaviors;
using TournamentAssistant.Interop;
using TournamentAssistant.UnityUtilities;
using TournamentAssistantShared.Models;
using TournamentAssistantShared.Utilities;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Logger = TournamentAssistantShared.Logger;
using Response = TournamentAssistantShared.Models.Packets.Response;

namespace TournamentAssistant.UI.FlowCoordinators
{
    abstract class FlowCoordinatorWithClient : FlowCoordinator, IFinishableFlowCoordinator
    {
        public event Action DidFinishEvent;

        public CoreServer Server { get; set; }

        protected void RaiseDidFinishEvent() => DidFinishEvent?.Invoke();

        protected bool ShouldDismissOnReturnToMenu { get; set; }
        protected PluginClient Client { get; set; }

        private bool _didAttemptConnectionYet;
        private bool _didCreateClient;

        protected void SetBackButtonVisibility(bool enable)
        {
            UnityMainThreadTaskScheduler.Factory.StartNew(() =>
            {
                showBackButton = enable;

                var screenSystem = this.GetField<ScreenSystem>("_screenSystem", typeof(FlowCoordinator));
                screenSystem.SetBackButton(enable, false);
            });
        }

        protected void SetBackButtonInteractivity(bool enable)
        {
            UnityMainThreadTaskScheduler.Factory.StartNew(() =>
            {
                var screenSystem = this.GetField<ScreenSystem>("_screenSystem", typeof(FlowCoordinator));
                screenSystem.GetField<Button>("_backButton").interactable = enable;
            });
        }

        protected override void DidActivate(bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling)
        {
            if (addedToHierarchy)
            {
                _didAttemptConnectionYet = false;
                SceneManager.sceneLoaded += OnSceneLoaded;
                SceneManager.sceneUnloaded += OnSceneUnloaded;
            }
        }

        protected override void DidDeactivate(bool removedFromHierarchy, bool screenSystemDisabling)
        {
            if (removedFromHierarchy)
            {
                DeactivateClient();
                SceneManager.sceneLoaded -= OnSceneLoaded;
                SceneManager.sceneUnloaded -= OnSceneUnloaded;
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (scene.name == "GameCore")
            {
                if ((Client?.Connected ?? false) && Client.SelectedTournament != null)
                {
                    var tournament = Client.StateManager.GetTournament(Client.SelectedTournament);
                    if (tournament?.Settings?.EnableReplayStreaming == true && ReplayStreamer.Instance == null)
                    {
                        ReplayStreamer.Client = Client;
                        ReplayStreamer.Tournament = tournament;
                        ReplayStreamer.Match = string.IsNullOrEmpty(Client.CurrentMatch)
                            ? null
                            : Client.StateManager.GetMatch(Client.SelectedTournament, Client.CurrentMatch);
                        if (ReplayStreamer.Match != null)
                            ReplayStreamer.GameplayParameters = ReplayStreamer.Match.SelectedMap?.GameplayParameters;
                        new GameObject("TA Replay Streamer").AddComponent<ReplayStreamer>();
                    }

                    if (tournament?.Settings?.EnableReplayRecording == true && ReplayRecorder.Instance == null)
                    {
                        ReplayRecorder.Client = Client;
                        ReplayRecorder.Tournament = tournament;
                        ReplayRecorder.Match = string.IsNullOrEmpty(Client.CurrentMatch)
                            ? null
                            : Client.StateManager.GetMatch(Client.SelectedTournament, Client.CurrentMatch);

                        // Qualifier plays have no match, QualifierCoordinator hands the map it is playing to the streamer instead
                        ReplayRecorder.GameplayParameters = ReplayRecorder.Match?.SelectedMap?.GameplayParameters ?? ReplayStreamer.GameplayParameters;
                        new GameObject("TA Replay Recorder").AddComponent<ReplayRecorder>();
                    }

                    // If Client.CurrentMatch is not set, this is a Qualifier play
                    if (Client.CurrentMatch != null)
                    {
                        // Add the score monitor so coordinators and overlays can see realtime score updates
                        if (ScoreMonitor.Instance == null)
                        {
                            ScoreMonitor.Client = Client;
                            ScoreMonitor.Tournament = Client.StateManager.GetTournament(Client.SelectedTournament);
                            ScoreMonitor.Match = Client.StateManager.GetMatch(Client.SelectedTournament, Client.CurrentMatch);
                            new GameObject("ScoreMonitor").AddComponent<ScoreMonitor>();
                        }

                        if (Plugin.UseFloatingScoreboard && FloatingScoreScreen.Instance == null)
                        {
                            FloatingScoreScreen.Client = Client;
                            FloatingScoreScreen.Tournament = Client.StateManager.GetTournament(Client.SelectedTournament);
                            FloatingScoreScreen.Match = Client.StateManager.GetMatch(Client.SelectedTournament, Client.CurrentMatch);
                            new GameObject("FloatingScoreScreen").AddComponent<FloatingScoreScreen>();

                            Plugin.UseFloatingScoreboard = false;
                        }
                    }

                    if (Plugin.DisableFail)
                    {
                        AntiFail.AllowFail = false;
                        Plugin.DisableFail = false;
                    }

                    if (Plugin.UseSync && SyncHandler.Instance == null)
                    {
                        Logger.Warning("Adding sync handler");
                        new GameObject("SyncHandler").AddComponent<SyncHandler>();
                        Plugin.UseSync = false;
                    }
                    else if (Plugin.StartCountdownMs > 0 && SyncHandler.Instance == null)
                    {
                        // countdown reuses the streamsync pause and auto-resumes when done
                        Logger.Warning($"Adding sync handler with a {Plugin.StartCountdownMs}ms countdown");
                        SyncHandler.CountdownMs = Plugin.StartCountdownMs;
                        new GameObject("SyncHandler").AddComponent<SyncHandler>();
                    }

                    Plugin.StartCountdownMs = 0;

                    if (Plugin.DisablePause)
                    {
                        AntiPause.AllowPause = false;
                        Plugin.DisablePause = false;
                    }

                    if (Plugin.QualifierDisablePause)
                    {
                        AntiPause.AllowContinueAfterPause = false;
                        Plugin.QualifierDisablePause = false;
                    }

                    if (Plugin.DisableRestart)
                    {
                        AntiPause.AllowRestart = false;
                        Plugin.DisableRestart = false;
                    }

                    // Tell the server we're in-game, if applicable
                    if (!string.IsNullOrEmpty(Client.SelectedTournament))
                    {
                        var player = Client.StateManager.GetUser(Client.SelectedTournament, Client.StateManager.GetSelfGuid());
                        if (player != null)
                        {
                            player.PlayState = User.PlayStates.InGame;
                            Task.Run(() => Client.UpdateUser(Client.SelectedTournament, player));
                        }
                    }
                }
            }
        }

        private void OnSceneUnloaded(Scene scene)
        {
            if (scene.name == "GameCore")
            {
                if ((Client?.Connected ?? false) && Client.SelectedTournament != null)
                {
                    AntiFail.AllowFail = true;
                    AntiPause.AllowPause = true;
                    AntiPause.AllowContinueAfterPause = true;
                    AntiPause.AllowRestart = true;

                    if (ScoreMonitor.Instance != null)
                    {
                        ScoreMonitor.Destroy();
                    }

                    if (ReplayStreamer.Instance != null)
                    {
                        ReplayStreamer.Destroy();
                    }

                    if (ReplayRecorder.Instance != null)
                    {
                        ReplayRecorder.Destroy();
                    }

                    if (SyncHandler.Instance != null)
                    {
                        SyncHandler.Destroy();
                    }

                    if (FloatingScoreScreen.Instance != null)
                    {
                        FloatingScoreScreen.Destroy();
                    }

                    // Tell the server we're no longer in-game, if applicable
                    if (!string.IsNullOrEmpty(Client.SelectedTournament))
                    {
                        var player = Client.StateManager.GetUser(Client.SelectedTournament, Client.StateManager.GetSelfGuid());
                        if (player != null)
                        {
                            player.PlayState = Plugin.PreviousPlayState; // If this is unset, it defaults to 0, which is conveniently InMenu
                            Task.Run(() => Client.UpdateUser(Client.SelectedTournament, player));
                        }
                    }
                }
                if (ShouldDismissOnReturnToMenu)
                {
                    UnityMainThreadTaskScheduler.Factory.StartNew(Dismiss);
                }
            }
        }

        // False while something has to be answered before connecting; whatever asks then calls StartConnecting itself
        protected virtual bool ConnectsWhenOpened => true;

        protected override void TransitionDidFinish()
        {
            base.TransitionDidFinish();

            if (ConnectsWhenOpened) StartConnecting();
        }

        protected void StartConnecting()
        {
            if (_didAttemptConnectionYet) return;
            _didAttemptConnectionYet = true;

            SetBackButtonVisibility(true);
            SetBackButtonInteractivity(false);

            //TODO: Review whether this could cause issues. Probably need debouncing or something similar
            Task.Run(async () =>
            {
                // If anything throws before we get to connect, neither connect event fires,
                // so we have to give the back button back ourselves or it's locked for good
                try
                {
                    var user = await GetUserInfo.GetUserAsync();
                    await ActivateClient(user.userName, user.platformUserId);
                }
                catch (Exception e)
                {
                    Logger.Error($"Failed to start the client: {e}");
                    SetBackButtonInteractivity(true);
                    await FailedToConnectToServer(null);
                }
            });
        }

        private async Task Client_ConnectedToServer(Response.Connect response)
        {
            SetBackButtonInteractivity(true);
            await ConnectedToServer(response);
        }

        private async Task Client_FailedToConnectToServer(Response.Connect response)
        {
            SetBackButtonInteractivity(true);
            await FailedToConnectToServer(response);
        }

        private async Task ActivateClient(string username, string userId)
        {
            if (Client == null || Client?.Connected == false)
            {
                Client = new PluginClient(Server.Address, Server.WebsocketPort);
                Client.SetPluginList(Plugin.GetPluginList());
                Client.SetAuthToken(TAAuthLibraryWrapper.GetToken(username, userId));
                _didCreateClient = true;
            }
            Client.ConnectedToServer += Client_ConnectedToServer;
            Client.FailedToConnectToServer += Client_FailedToConnectToServer;
            Client.ServerDisconnected += ServerDisconnected;

            if (Client?.Connected == false) await Client.Connect();
        }

        private void DeactivateClient()
        {
            if (Client == null) return;

            // These have to match what ActivateClient subscribed, or the handlers leak onto a shared client
            Client.ConnectedToServer -= Client_ConnectedToServer;
            Client.FailedToConnectToServer -= Client_FailedToConnectToServer;
            Client.ServerDisconnected -= ServerDisconnected;

            if (_didCreateClient) Client.Shutdown();
        }

        public virtual void Dismiss()
        {
            RaiseDidFinishEvent();
        }

        //This is here just in case the user quits the game after having connected to the server
        public void OnApplicationQuit()
        {
            DeactivateClient();
        }

        protected virtual Task ConnectedToServer(Response.Connect response)
        {
            //In case this coordiator is reused, re-set the dismiss-on-disconnect flag
            ShouldDismissOnReturnToMenu = false;

            return Task.CompletedTask;
        }

        protected virtual Task FailedToConnectToServer(Response.Connect response) { return Task.CompletedTask; }

        protected virtual Task ServerDisconnected()
        {
            // The back button belongs to the whole menu, so if a match had it locked when we lost the
            // server, it would stay locked after we leave. Nothing can lock us in anymore, so unlock it
            SetBackButtonInteractivity(true);

            //There's no recourse but to boot the client out if the server disconnects
            //Only the coordinator that created the client should do this, it can handle
            //dismissing any of its children as well
            if (_didCreateClient && Plugin.IsInMenu())
            {
                UnityMainThreadTaskScheduler.Factory.StartNew(Dismiss);
            }

            //If we're not currently in the menu and/or we're not the parent FlowCoordinatorWithClient,
            //we can use this to know that we should dismiss ourself when we get back from the game scene
            ShouldDismissOnReturnToMenu = true;

            return Task.CompletedTask;
        }
    }
}
