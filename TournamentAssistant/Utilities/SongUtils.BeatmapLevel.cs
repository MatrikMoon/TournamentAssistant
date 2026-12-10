#if BS_1_39_1_OR_NEWER
#if BS_1_42_0_OR_NEWER
using BGLib.Polyglot;
#endif
using IPA.Utilities.Async;
using SongCore;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TournamentAssistantShared.Utilities;
using UnityEngine;
using Logger = TournamentAssistantShared.Logger;

// Level lookup and playing on 1.39.1 and newer, where levels are BeatmapLevel and difficulties are BeatmapKey.
// The older equivalent is in SongUtils.PreviewBeatmapLevel.cs
namespace TournamentAssistant.Utilities
{
    public partial class SongUtils
    {
        private static void Loader_SongsLoadedEvent(Loader _, ConcurrentDictionary<string, BeatmapLevel> __)
        {
            RefreshLoadedSongs();
        }

        // Returns the closest difficulty to the one provided, preferring lower difficulties first if any exist
        public static BeatmapKey GetClosestDifficultyPreferLower(BeatmapLevel level, BeatmapDifficulty difficulty, string characteristic)
        {
            // First, look at the characteristic parameter. If there's something useful in there, we try to use it, but fall back to Standard
            var desiredCharacteristic = level.GetBeatmapKeys().FirstOrDefault(x => x.beatmapCharacteristic.serializedName == characteristic).beatmapCharacteristic ?? level.GetBeatmapKeys().First().beatmapCharacteristic;

            var availableMaps =
                level
                .GetBeatmapKeys()
                .Where(x => x.beatmapCharacteristic.serializedName == desiredCharacteristic.serializedName)
                .OrderBy(x => x.difficulty)
                .ToArray();

            BeatmapKey? ret = availableMaps.Cast<BeatmapKey?>().FirstOrDefault(x => x.Value.difficulty == difficulty);
            ret = ret != null && (!ret.Value.levelId.StartsWith("custom_level_") || HasRequirements(ret.Value)) ? ret : null;

            ret ??= GetLowerDifficulty(availableMaps, difficulty, desiredCharacteristic);
            ret ??= GetHigherDifficulty(availableMaps, difficulty, desiredCharacteristic);

            if (ret is not BeatmapKey selectedKey)
            {
                throw new InvalidOperationException($"No selectable beatmap found for characteristic '{desiredCharacteristic.serializedName}' near difficulty '{difficulty}'.");
            }

            return selectedKey;
        }

        // Returns the next-lowest difficulty to the one provided
        private static BeatmapKey? GetLowerDifficulty(BeatmapKey[] availableMaps, BeatmapDifficulty difficulty, BeatmapCharacteristicSO characteristic)
        {
            BeatmapKey? ret = availableMaps.Cast<BeatmapKey?>().TakeWhile(x => x.Value.difficulty < difficulty).LastOrDefault();
            return ret != null && (!ret.Value.levelId.StartsWith("custom_level_") || HasRequirements(ret.Value)) ? ret : null;
        }

        // Returns the next-highest difficulty to the one provided
        private static BeatmapKey? GetHigherDifficulty(BeatmapKey[] availableMaps, BeatmapDifficulty difficulty, BeatmapCharacteristicSO characteristic)
        {
            BeatmapKey? ret = availableMaps.Cast<BeatmapKey?>().SkipWhile(x => x.Value.difficulty < difficulty).FirstOrDefault();
            return ret != null && (!ret.Value.levelId.StartsWith("custom_level_") || HasRequirements(ret.Value)) ? ret : null;
        }

        public static void RefreshLoadedSongs()
        {
            if (_beatmapLevelsModel == null)
            {
                var mainFlowCoordinator = Resources.FindObjectsOfTypeAll<MainFlowCoordinator>().First();
                _beatmapLevelsModel = mainFlowCoordinator.GetField<BeatmapLevelsModel>("_beatmapLevelsModel");
            }

            var newLevelList = new List<BeatmapLevel>();
            var newLevelsById = new Dictionary<string, BeatmapLevel>(StringComparer.OrdinalIgnoreCase);
            foreach (var pack in _beatmapLevelsModel.GetAllPacks())
            {
                foreach (var level in pack.AllBeatmapLevels())
                {
                    newLevelList.Add(level);
                    // Keep the first occurrence if a level appears in multiple packs.
                    if (!newLevelsById.ContainsKey(level.levelID))
                    {
                        newLevelsById.Add(level.levelID, level);
                    }
                }
            }

            masterLevelList = newLevelList;
            levelsById = newLevelsById;
        }

        public static bool HasRequirements(BeatmapKey key)
        {
#if BS_1_40_8_OR_NEWER
            var extras = Collections.GetCustomLevelSongData(key.levelId);
#else
            var extras = Collections.RetrieveExtraSongData(key.levelId);
#endif
            var requirements = extras?._difficulties
                .FirstOrDefault(x => x._beatmapCharacteristicName == key.beatmapCharacteristic.serializedName && x._difficulty == key.difficulty)
                ?.additionalDifficultyData._requirements;

            Logger.Debug($"{key.levelId} is a custom level, checking requirements for {key.beatmapCharacteristic.serializedName}/{key.difficulty}...");
            if ((requirements?.Count() > 0) && !requirements.All(Collections.capabilities.Contains))
            {
                Logger.Debug($"At leat one requirement not met: {string.Join(", ", requirements)}");
                return false;
            }
            Logger.Debug("Requirements met");
            return true;
        }

        public static async Task<bool> HasDLCLevel(string levelId)
        {
            BeatmapLevelsModel beatmapLevelsModel = null;

            await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
            {
                var mainFlowCoordinator = Resources.FindObjectsOfTypeAll<MainFlowCoordinator>().First();
                beatmapLevelsModel = mainFlowCoordinator.GetField<BeatmapLevelsModel>("_beatmapLevelsModel");
            });

            if (beatmapLevelsModel != null)
            {
                return await beatmapLevelsModel.entitlements.GetLevelEntitlementStatusAsync(levelId, CancellationToken.None) == EntitlementStatus.Owned;
            }

            return false;
        }

        // playerOverrideLightshowColors only exists in the game from 1.40.8, and is ignored before that
        public static async void PlaySong(BeatmapKey key, OverrideEnvironmentSettings overrideEnvironmentSettings = null, ColorScheme colorScheme = null, bool playerOverrideLightshowColors = false, GameplayModifiers gameplayModifiers = null, PlayerSpecificSettings playerSettings = null, Action<StandardLevelScenesTransitionSetupDataSO, LevelCompletionResults> songFinishedCallback = null, Action<LevelScenesTransitionSetupDataSO, LevelCompletionResults> songRestartedCallback = null)
        {
            var level = GetLevelById(key.levelId);
            if (level == null)
            {
                Logger.Warning($"Could not find {key.levelId} in the level list");
                return;
            }

            if (await HasDLCLevel(key.levelId))
            {
                // TODO: Maybe I should actually use the starter?
                var simpleLevelStarter = Resources.FindObjectsOfTypeAll<SimpleLevelStarter>().First();

                // Try to get overridden colors if this is a custom level
                ColorScheme beatmapOverrideColorScheme = null;
                /*if (level.levelID.StartsWith("custom_level_"))
                {
                    beatmapOverrideColorScheme = level.GetColorScheme(characteristic, key.difficulty);
                }*/

                // StartStandardLevel's parameters change in most game updates, so each argument is marked with the versions that take it
                MenuTransitionsHelper _menuSceneSetupData = Resources.FindObjectsOfTypeAll<MenuTransitionsHelper>().First();
                _menuSceneSetupData.StartStandardLevel(
                    "Solo",
                    key,
                    level,
                    overrideEnvironmentSettings,
                    colorScheme,
#if BS_1_40_8_OR_NEWER
                    playerOverrideLightshowColors || colorScheme != null,
#endif
#if !BS_1_41_1_OR_NEWER
                    beatmapOverrideColorScheme,
#endif
                    gameplayModifiers ?? new GameplayModifiers(),
                    playerSettings ?? new PlayerSpecificSettings(),
                    null,
                    simpleLevelStarter.GetField<EnvironmentsListModel>("_environmentsListModel"),
#if BS_1_42_0_OR_NEWER
                    new GameplayAdditionalInformation(Localization.Get("BUTTON_MENU")),
#else
                    "Menu",
                    false,
                    false,  /* TODO: start paused? Worth looking into to replace the old hacky function */
#endif
                    null,
                    null,
                    (standardLevelScenesTransitionSetupData, results) => songFinishedCallback?.Invoke(standardLevelScenesTransitionSetupData, results),
                    (levelScenesTransitionSetupData, results) => songRestartedCallback?.Invoke(levelScenesTransitionSetupData, results)
                );
            }
            else
            {
                Logger.Debug($"Skipping unowned DLC ({level.songName})");
            }
        }
    }
}
#endif
