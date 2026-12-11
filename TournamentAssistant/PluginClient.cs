using IPA.Utilities.Async;
using System;
using System.Linq;
using System.Threading.Tasks;
using TournamentAssistant.Behaviors;
using TournamentAssistant.Interop;
using TournamentAssistant.UnityUtilities;
using TournamentAssistant.Utilities;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using TournamentAssistantShared.Models.Packets;
using UnityEngine;
using static TournamentAssistantShared.Models.GameplayModifiers;
using static TournamentAssistantShared.Models.PlayerSpecificSettings;
using Logger = TournamentAssistantShared.Logger;

namespace TournamentAssistant
{
    public class PluginClient(string endpoint, int port) : TAClient(endpoint, port)
    {
        public string SelectedTournament { get; set; }
        public string CurrentMatch { get; set; }

#if BS_1_39_1_OR_NEWER
        public event Func<BeatmapLevel, Task> LoadedSong;
        public event Func<BeatmapKey, GameplayModifiers, PlayerSpecificSettings, OverrideEnvironmentSettings, ColorScheme, bool, bool, bool, bool, int, Task> PlaySong;
#else
        public event Func<IBeatmapLevel, Task> LoadedSong;
        public event Func<IPreviewBeatmapLevel, BeatmapCharacteristicSO, BeatmapDifficulty, GameplayModifiers, PlayerSpecificSettings, OverrideEnvironmentSettings, ColorScheme, bool, bool, bool, bool, int, Task> PlaySong;
#endif

        protected override async Task Client_PacketReceived(Packet packet)
        {
            await base.Client_PacketReceived(packet);

            if (packet.packetCase == Packet.packetOneofCase.Command)
            {
                var command = packet.Command;
                if (command.ReturnToMenu)
                {
                    // If we return to menu mid stream-sync, clear the screen overlay
                    ScreenOverlay.Instance?.Clear();
                    if (!Plugin.IsInMenu()) PlayerUtils.ReturnToMenu();
                }
                else if (command.StreamSyncShowImage)
                {
                    var showImage = command.StreamSyncShowImage;
                    if (showImage)
                    {
                        ScreenOverlay.Instance?.ShowPng();
                    }
                    else
                    {
                        ScreenOverlay.Instance?.Clear();
                    }
                }
                else if (command.DelayTestFinish)
                {
                    await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
                    {
                        ScreenOverlay.Instance?.Clear();
                        if (SyncHandler.Instance != null)
                        {
                            SyncHandler.Instance.Resume();
                            SyncHandler.Destroy();
                        }
                    });
                }
                else if (command.TypeCase == Command.TypeOneofCase.play_song)
                {
                    var playSong = command.play_song;
                    var levelId = playSong.GameplayParameters.Beatmap.LevelId.ToUpper();
                    var characteristicName = playSong.GameplayParameters.Beatmap.Characteristic?.SerializedName;
                    var desiredDifficulty = (BeatmapDifficulty)playSong.GameplayParameters.Beatmap.Difficulty;

                    // Look everything up on the main thread, since the level list is rebuilt there when songs refresh.
                    // If the map, characteristic or difficulty isn't there, don't throw (which used to silently leave the
                    // player sitting in the menu while everyone else played), and don't play something else instead
#if BS_1_39_1_OR_NEWER
                    BeatmapLevel desiredLevel = null;
                    BeatmapKey? desiredKey = null;
#else
                    IPreviewBeatmapLevel desiredLevel = null;
                    BeatmapCharacteristicSO desiredCharacteristic = null;
#endif
                    var playerData = await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
                    {
                        desiredLevel = SongUtils.GetLevelById(levelId);
#if BS_1_39_1_OR_NEWER
                        if (desiredLevel != null)
                        {
                            desiredKey = desiredLevel.GetBeatmapKeys()
                                .Cast<BeatmapKey?>()
                                .FirstOrDefault(x =>
                                    (string.IsNullOrEmpty(characteristicName) || x.Value.beatmapCharacteristic.serializedName == characteristicName) &&
                                    x.Value.difficulty == desiredDifficulty);

                            if (desiredKey != null && desiredKey.Value.levelId.StartsWith("custom_level_") && !SongUtils.HasRequirements(desiredKey.Value))
                            {
                                desiredKey = null;
                            }
                        }
#else
                        var beatmapSet = string.IsNullOrEmpty(characteristicName)
                            ? desiredLevel?.previewDifficultyBeatmapSets?.FirstOrDefault()
                            : desiredLevel?.previewDifficultyBeatmapSets?.FirstOrDefault(x => x.beatmapCharacteristic.serializedName == characteristicName);
                        if (beatmapSet != null && beatmapSet.beatmapDifficulties.Contains(desiredDifficulty))
                        {
                            desiredCharacteristic = beatmapSet.beatmapCharacteristic;
                        }
#endif

                        return Resources.FindObjectsOfTypeAll<PlayerDataModel>().First().playerData;
                    });

#if BS_1_39_1_OR_NEWER
                    if (desiredLevel == null || desiredKey == null)
#else
                    if (desiredLevel == null || desiredCharacteristic == null)
#endif
                    {
                        Logger.Error($"Can't play {levelId} ({characteristicName} {desiredDifficulty}): {(desiredLevel == null ? "the map isn't loaded" : "it doesn't have that characteristic/difficulty")}");
                        return;
                    }

#if BS_1_39_1_OR_NEWER
                    var key = desiredKey.Value;

#endif
                    var playerSettings = playerData.playerSpecificSettings;

                    // We have to recreate all this to be sure autorestart is disabled, even if the coordinator hasn't specified any player settings
                    playerSettings = new PlayerSpecificSettings(
                        playerSettings.leftHanded,
                        playerSettings.playerHeight,
                        playerSettings.automaticPlayerHeight,
                        playerSettings.sfxVolume,
                        playerSettings.reduceDebris,
                        playerSettings.noTextsAndHuds,
                        playerSettings.noFailEffects,
                        playerSettings.advancedHud,
                        false, // playerSettings.autoRestart,
                        playerSettings.saberTrailIntensity,
                        playerSettings.noteJumpDurationTypeSettings,
                        playerSettings.noteJumpFixedDuration,
                        playerSettings.noteJumpStartBeatOffset,
                        playerSettings.hideNoteSpawnEffect,
                        playerSettings.adaptiveSfx,
                        playerSettings.arcsHapticFeedback,
#if BS_1_34_2_OR_NEWER
                        playerSettings.arcVisibility,
                        playerSettings.environmentEffectsFilterDefaultPreset,
                        playerSettings.environmentEffectsFilterExpertPlusPreset,
                        playerSettings.headsetHapticIntensity
#else
                        playerSettings.arcsVisible,
                        playerSettings.environmentEffectsFilterDefaultPreset,
                        playerSettings.environmentEffectsFilterExpertPlusPreset
#endif
                        );

                    // Override defaults if we have forced options enabled
                    if (playSong.GameplayParameters.PlayerSettings.Options != PlayerOptions.NoPlayerOptions)
                    {
                        playerSettings = new PlayerSpecificSettings(
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.LeftHanded),
                            playSong.GameplayParameters.PlayerSettings.PlayerHeight,
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.AutoPlayerHeight),
                            playSong.GameplayParameters.PlayerSettings.SfxVolume,
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.ReduceDebris),
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.NoHud),
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.NoFailEffects),
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.AdvancedHud),
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.AutoRestart),
                            playSong.GameplayParameters.PlayerSettings.SaberTrailIntensity,
                            (NoteJumpDurationTypeSettings)playSong.GameplayParameters.PlayerSettings.note_jump_duration_type_settings,
                            playSong.GameplayParameters.PlayerSettings.NoteJumpFixedDuration,
                            playSong.GameplayParameters.PlayerSettings.NoteJumpStartBeatOffset,
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.HideNoteSpawnEffect),
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.AdaptiveSfx),
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.ArcsHapticFeedback),
                            (ArcVisibilityType)playSong.GameplayParameters.PlayerSettings.arc_visibility_type,
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.StaticLights)
                                ? EnvironmentEffectsFilterPreset.NoEffects
                                : EnvironmentEffectsFilterPreset.AllEffects,
                            playSong.GameplayParameters.PlayerSettings.Options.HasFlag(PlayerOptions.StaticLights)
                                ? EnvironmentEffectsFilterPreset.NoEffects
#if BS_1_34_2_OR_NEWER
                                : EnvironmentEffectsFilterPreset.AllEffects,
                            0.7f
#else
                                : EnvironmentEffectsFilterPreset.AllEffects
#endif
                        );
                    }

                    var songSpeed = GameplayModifiers.SongSpeed.Normal;
                    if (playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.SlowSong))
                        songSpeed = GameplayModifiers.SongSpeed.Slower;
                    if (playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.FastSong))
                        songSpeed = GameplayModifiers.SongSpeed.Faster;
                    if (playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.SuperFastSong))
                        songSpeed = GameplayModifiers.SongSpeed.SuperFast;

                    var gameplayModifiers = new GameplayModifiers(
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.BatteryEnergy)
                            ? GameplayModifiers.EnergyType.Battery
                            : GameplayModifiers.EnergyType.Bar,
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.NoFail) && !Plugin.DisableFail,
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.InstaFail),
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.FailOnClash),
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.NoObstacles)
                            ? GameplayModifiers.EnabledObstacleType.NoObstacles
                            : GameplayModifiers.EnabledObstacleType.All,
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.NoBombs),
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.FastNotes),
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.StrictAngles),
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.DisappearingArrows),
                        songSpeed,
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.NoArrows),
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.GhostNotes),
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.ProMode) || playerData.gameplayModifiers.proMode, // Allow players to override promode setting,
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.ZenMode),
                        playSong.GameplayParameters.GameplayModifiers.Options.HasFlag(GameOptions.SmallCubes)
                    );

                    var colorScheme = playerData.colorSchemesSettings.overrideDefaultColors
                        ? playerData.colorSchemesSettings.GetSelectedColorScheme()
                        : null;

                    // Disable score submission if nofail is on. This is specifically for Hidden Sabers, though it may stay longer
                    if (playSong.GameplayParameters.DisableScoresaberSubmission)
                    {
                        BS_Utils.Gameplay.ScoreSubmission.DisableSubmission(Constants.NAME);
                    }

                    if (playSong.GameplayParameters.DisableCustomNotesOnStream)
                    {
                        EnableHMDOnly();
                    }

#if BS_1_39_1_OR_NEWER
                    PlaySong?.Invoke(key, gameplayModifiers,
#else
                    PlaySong?.Invoke(desiredLevel, desiredCharacteristic, desiredDifficulty, gameplayModifiers,
#endif
                        playerSettings, playerData.overrideEnvironmentSettings, colorScheme, playSong.GameplayParameters.ShowScoreboard,
                        playSong.GameplayParameters.UseSync, playSong.GameplayParameters.DisableFail, playSong.GameplayParameters.DisablePause, playSong.GameplayParameters.CountdownMs);
                }
                else if (command.TypeCase == Command.TypeOneofCase.modify_gameplay)
                {
                    var modifyGameplay = command.modify_gameplay;

                    BS_Utils.Gameplay.ScoreSubmission.DisableSubmission(Constants.NAME);

                    if (modifyGameplay.modifier == Command.ModifyGameplay.Modifier.InvertColors)
                    {
                        MidPlayModifiers.InvertColors = !MidPlayModifiers.InvertColors;
                    }
                    else if (modifyGameplay.modifier == Command.ModifyGameplay.Modifier.InvertHandedness)
                    {
                        MidPlayModifiers.InvertHands = !MidPlayModifiers.InvertHands;
                    }
                    else if (modifyGameplay.modifier == Command.ModifyGameplay.Modifier.DisableBlueNotes)
                    {
                        MidPlayModifiers.DisableBlueNotes = !MidPlayModifiers.DisableBlueNotes;
                    }
                    else if (modifyGameplay.modifier == Command.ModifyGameplay.Modifier.DisableRedNotes)
                    {
                        MidPlayModifiers.DisableRedNotes = !MidPlayModifiers.DisableRedNotes;
                    }
                }
                else if (command.TypeCase == Command.TypeOneofCase.show_color_for_stream_sync)
                {
                    var showColorForStreamSync = command.show_color_for_stream_sync;
                    ScreenOverlay.Instance?.ShowColor(showColorForStreamSync.Color);
                }
            }
            else if (packet.packetCase == Packet.packetOneofCase.Request)
            {
                var request = packet.Request;
                if (request.TypeCase == Request.TypeOneofCase.load_song)
                {
                    var loadSong = request.load_song;

                    if (!Plugin.IsInMenu())
                    {
                        await SendResponse([packet.From], new Response
                        {
                            Type = Response.ResponseType.Fail,
                            RespondingToPacketId = packet.Id,
                            load_song = new Response.LoadSong
                            {
                                LevelId = loadSong.LevelId,
                                Message = "You cannot have a player download a map while they're playing"
                            }
                        });
                        return;
                    }

#if BS_1_39_1_OR_NEWER
                    Action<BeatmapLevel> songLoaded = (loadedLevel) =>
#else
                    Action<IBeatmapLevel> songLoaded = (loadedLevel) =>
#endif
                    {
                        Task.Run(async () =>
                        {
                            // Send updated download status
                            await UpdateDownloadState(User.DownloadStates.Downloaded);

                            var level = new Beatmap
                            {
                                LevelId = loadedLevel.levelID,
                                Name = loadedLevel.songName,
                            };

                            // Not sure this is used anywhere... Shame. It's always been a pain to deal with
                            /*level.Characteristics.AddRange(loadedLevel.previewDifficultyBeatmapSets.Select(x => new Characteristic
                            {
                                SerializedName = x.beatmapCharacteristic.serializedName,
                                Difficulties = x.beatmapDifficulties.Select(x => (int)x).ToArray()
                            }));*/

                            await SendResponse([packet.From], new Response
                            {
                                Type = Response.ResponseType.Success,
                                RespondingToPacketId = packet.Id,
                                load_song = new Response.LoadSong
                                {
                                    LevelId = loadedLevel.levelID
                                }
                            });
                        });

                        // Notify any listeners of the client that a song has been loaded
                        LoadedSong?.Invoke(loadedLevel);
                    };

                    async Task loadSongFailed()
                    {
                        await UpdateDownloadState(User.DownloadStates.DownloadError);

                        await SendResponse([packet.From], new Response
                        {
                            Type = Response.ResponseType.Fail,
                            RespondingToPacketId = packet.Id,
                            load_song = new Response.LoadSong
                            {
                                LevelId = loadSong.LevelId
                            }
                        });
                    }

                    // LoadSong (or, from 1.39.1, the refreshed level list) can come back without the song, so report that
                    // as a failure instead of leaving the coordinator waiting for a response
                    async Task loadLevel()
                    {
#if BS_1_39_1_OR_NEWER
                        var level = SongUtils.GetLevelById(loadSong.LevelId);
#else
                        var level = await SongUtils.LoadSong(loadSong.LevelId);
#endif
                        if (level != null)
                        {
                            songLoaded(level);
                        }
                        else
                        {
                            await loadSongFailed();
                        }
                    }

                    if (SongUtils.GetLevelById(loadSong.LevelId) != null)
                    {
                        await loadLevel();
                    }
                    else
                    {
                        async void loadSongAction(string hash, bool succeeded)
                        {
                            try
                            {
                                if (succeeded)
                                {
                                    await loadLevel();
                                }
                                else
                                {
                                    await loadSongFailed();
                                }
                            }
                            catch (Exception e)
                            {
                                Logger.Error($"Error while loading downloaded song: {e}");
                            }
                        }

                        await UpdateDownloadState(User.DownloadStates.Downloading);

                        SongDownloader.DownloadSong(
                            loadSong.LevelId,
                            songDownloaded: loadSongAction,
                            downloadProgressChanged: (hash, progress) => Logger.Debug($"DOWNLOAD PROGRESS ({hash}): {progress}"),
                            customHostUrl: loadSong.CustomHostUrl);
                    }
                }
                else if (request.TypeCase == Request.TypeOneofCase.preload_image_for_stream_sync)
                {
                    var file = request.preload_image_for_stream_sync;

                    var pngBytes = file.Compressed ? CompressionUtils.Decompress(file.Data.ToArray()) : file.Data.ToArray();
                    ScreenOverlay.Instance.SetPngBytes(pngBytes);

                    await SendResponse([packet.From], new Response
                    {
                        Type = Response.ResponseType.Success,
                        RespondingToPacketId = packet.Id,
                        preload_image_for_stream_sync = new Response.PreloadImageForStreamSync
                        {
                            FileId = file.FileId
                        }
                    });
                }
            }
        }

        private async Task UpdateDownloadState(User.DownloadStates downloadState)
        {
            // We may have been removed from the tournament while the song was downloading
            var user = StateManager.GetUser(SelectedTournament, StateManager.GetSelfGuid());
            if (user == null)
            {
                return;
            }

            user.DownloadState = downloadState;
            await UpdateUser(SelectedTournament, user);
        }

        // Broken off so that if custom notes isn't installed, we don't try to load anything from it
        private static void EnableHMDOnly()
        {
            CustomNotesInterop.EnableHMDOnly();
        }
    }
}