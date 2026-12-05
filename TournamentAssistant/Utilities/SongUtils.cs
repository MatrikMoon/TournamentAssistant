using IPA.Utilities;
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
using static ScoreModel;
using Logger = TournamentAssistantShared.Logger;

namespace TournamentAssistant.Utilities
{
    public class SongUtils
    {
        private static BeatmapLevelsModel _beatmapLevelsModel;

        // in-flight level loads (main thread only), shared by level id so concurrent loads don't cancel each other
        private static readonly Dictionary<string, Task<BeatmapLevelsModel.GetBeatmapLevelResult?>> runningLevelLoads = new();

        public static List<IPreviewBeatmapLevel> masterLevelList;

        // index of masterLevelList by level id (case-insensitive), swapped as a whole on refresh
        private static Dictionary<string, IPreviewBeatmapLevel> levelsById = new(StringComparer.OrdinalIgnoreCase);

        public static IPreviewBeatmapLevel GetLevelById(string levelId)
        {
            if (string.IsNullOrEmpty(levelId))
            {
                return null;
            }

            return levelsById.TryGetValue(levelId, out var level) ? level : null;
        }

        public static void OnEnable()
        {
            Loader.SongsLoadedEvent += Loader_SongsLoadedEvent;
        }

        private static void Loader_SongsLoadedEvent(Loader _, ConcurrentDictionary<string, CustomPreviewBeatmapLevel> __)
        {
            RefreshLoadedSongs();
        }

        // Returns the closest difficulty to the one provided, preferring lower difficulties first if any exist
        public static IDifficultyBeatmap GetClosestDifficultyPreferLower(IBeatmapLevel level, BeatmapDifficulty difficulty, string characteristic)
        {
            // First, look at the characteristic parameter. If there's something useful in there, we try to use it, but fall back to Standard
            var desiredCharacteristic = level.previewDifficultyBeatmapSets.FirstOrDefault(x => x.beatmapCharacteristic.serializedName == characteristic)?.beatmapCharacteristic ?? level.previewDifficultyBeatmapSets.First().beatmapCharacteristic;

            var availableMaps =
                level
                .beatmapLevelData
                .difficultyBeatmapSets
                .FirstOrDefault(x => x.beatmapCharacteristic.serializedName == desiredCharacteristic.serializedName)
                .difficultyBeatmaps
                .OrderBy(x => x.difficulty)
                .ToArray();

            var ret = availableMaps.FirstOrDefault(x => x.difficulty == difficulty);
            ret = ret is not CustomDifficultyBeatmap || HasRequirements(ret) ? ret : null;

            ret ??= GetLowerDifficulty(availableMaps, difficulty, desiredCharacteristic);
            ret ??= GetHigherDifficulty(availableMaps, difficulty, desiredCharacteristic);

            if (ret == null)
            {
                throw new InvalidOperationException($"No selectable beatmap found for characteristic '{desiredCharacteristic.serializedName}' near difficulty '{difficulty}'.");
            }

            return ret;
        }

        // Returns the next-lowest difficulty to the one provided
        private static IDifficultyBeatmap GetLowerDifficulty(IDifficultyBeatmap[] availableMaps, BeatmapDifficulty difficulty, BeatmapCharacteristicSO characteristic)
        {
            var ret = availableMaps.TakeWhile(x => x.difficulty < difficulty).LastOrDefault();
            return ret is not CustomDifficultyBeatmap || HasRequirements(ret) ? ret : null;
        }

        // Returns the next-highest difficulty to the one provided
        private static IDifficultyBeatmap GetHigherDifficulty(IDifficultyBeatmap[] availableMaps, BeatmapDifficulty difficulty, BeatmapCharacteristicSO characteristic)
        {
            var ret = availableMaps.SkipWhile(x => x.difficulty < difficulty).FirstOrDefault();
            return ret is not CustomDifficultyBeatmap || HasRequirements(ret) ? ret : null;
        }

        public static void RefreshLoadedSongs()
        {
            if (_beatmapLevelsModel == null) _beatmapLevelsModel = Resources.FindObjectsOfTypeAll<BeatmapLevelsModel>().First();

            var newLevelList = new List<IPreviewBeatmapLevel>();
            var newLevelsById = new Dictionary<string, IPreviewBeatmapLevel>(StringComparer.OrdinalIgnoreCase);

            foreach (var pack in _beatmapLevelsModel.allLoadedBeatmapLevelPackCollection.beatmapLevelPacks)
            {
                foreach (var level in pack.beatmapLevelCollection.beatmapLevels)
                {
                    newLevelList.Add(level);

                    // keep first occurrence if a level is in multiple packs
                    if (!newLevelsById.ContainsKey(level.levelID))
                    {
                        newLevelsById[level.levelID] = level;
                    }
                }
            }

            masterLevelList = newLevelList;
            levelsById = newLevelsById;

            // This snippet helps me build the hardcoded list that ends up in OstHelper.cs
            /*var output = string.Join("\n", _beatmapLevelsModel.allLoadedBeatmapLevelPackCollection.beatmapLevelPacks.Select(x => $@"
            new Pack
            {{
                PackID = ""{x.packID}"",
                PackName = ""{x.packName}"",
                SongDictionary = new Dictionary<string, string>
                {{{
                                string.Join(",\n", x.beatmapLevelCollection.beatmapLevels.Select(y => $"{{\"{y.levelID}\", \"{y.songName}\"}}").ToArray())
                }}}
            }},
            "));
            File.WriteAllText(Environment.CurrentDirectory + "\\songs.json", output);*/
        }

        public static bool HasRequirements(IDifficultyBeatmap map)
        {
            var extras = Collections.RetrieveExtraSongData(map.level.levelID);
            var characteristic = map.parentDifficultyBeatmapSet.beatmapCharacteristic;
            var requirements = extras?._difficulties
                .FirstOrDefault(x => (x._beatmapCharacteristicName == characteristic.serializedName || x._beatmapCharacteristicName == characteristic.characteristicNameLocalizationKey) && x._difficulty == map.difficulty)
                ?.additionalDifficultyData._requirements;

            Logger.Debug($"{map.level.songName} is a custom level, checking requirements for {characteristic.serializedName}/{map.difficulty}...");
            if ((requirements?.Count() > 0) && !requirements.All(Collections.capabilities.Contains))
            {
                Logger.Debug($"At leat one requirement not met: {string.Join(", ", requirements)}");
                return false;
            }
            Logger.Debug("Requirements met");
            return true;
        }

        public static float GetJumpDistance(float bpm, float njs, float offset)
        {
            float hjd(float bpm, float njs, float offset)
            {
                var num = 60f / bpm;
                var hjd = 4f;
                while (njs * num * hjd > 17.999f)
                    hjd /= 2f;

                hjd += offset;

                return Math.Max(hjd, 0.25f);
            }
            return njs * (60f / bpm) * hjd(bpm, njs, offset) * 2;
        }

        public static async Task<bool> HasDLCLevel(string levelId)
        {
            AdditionalContentModel additionalContentModel = null;

            await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
            {
                var beatmapLevelsModel = Resources.FindObjectsOfTypeAll<BeatmapLevelsModel>().FirstOrDefault();
                additionalContentModel = beatmapLevelsModel.GetField<AdditionalContentModel>("_additionalContentModel");
            });

            if (additionalContentModel != null)
            {
                return await additionalContentModel.GetLevelEntitlementStatusAsync(levelId, CancellationToken.None) == EntitlementStatus.Owned;
            }

            return false;
        }

        public static Task<BeatmapLevelsModel.GetBeatmapLevelResult?> GetLevelFromPreview(IPreviewBeatmapLevel level, BeatmapLevelsModel beatmapLevelsModel = null)
        {
            return UnityMainThreadTaskScheduler.Factory.StartNew(() =>
            {
                if (runningLevelLoads.TryGetValue(level.levelID, out var runningLoad))
                {
                    return runningLoad;
                }

                var load = LoadLevel(level.levelID, beatmapLevelsModel);

                if (!load.IsCompleted)
                {
                    runningLevelLoads[level.levelID] = load;
                }

                return load;
            }).Unwrap();
        }

        private static async Task<BeatmapLevelsModel.GetBeatmapLevelResult?> LoadLevel(string levelId, BeatmapLevelsModel beatmapLevelsModel)
        {
            try
            {
                beatmapLevelsModel ??= _beatmapLevelsModel ?? Resources.FindObjectsOfTypeAll<BeatmapLevelsModel>().FirstOrDefault();
                if (beatmapLevelsModel == null)
                {
                    return null;
                }

                var result = await beatmapLevelsModel.GetBeatmapLevelAsync(levelId, CancellationToken.None);
                if (result.isError || result.beatmapLevel == null)
                {
                    return null; //Null out entirely in case of error
                }

                return result;
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to load {levelId}: {e.Message}");
                return null;
            }
            finally
            {
                runningLevelLoads.Remove(levelId);
            }
        }

        public static async void PlaySong(IPreviewBeatmapLevel level, BeatmapCharacteristicSO characteristic, BeatmapDifficulty difficulty, OverrideEnvironmentSettings overrideEnvironmentSettings = null, ColorScheme colorScheme = null, GameplayModifiers gameplayModifiers = null, PlayerSpecificSettings playerSettings = null, Action<StandardLevelScenesTransitionSetupDataSO, LevelCompletionResults> songFinishedCallback = null, Action<LevelScenesTransitionSetupDataSO, LevelCompletionResults> songRestartedCallback = null)
        {
            Action<IBeatmapLevel> SongLoaded = (loadedLevel) =>
            {
                var difficultyBeatmap = loadedLevel.beatmapLevelData.GetDifficultyBeatmap(characteristic, difficulty);

                // Try to get overridden colors if this is a custom level
                ColorScheme beatmapOverrideColorScheme = null;
                CustomBeatmapLevel customBeatmapLevel = loadedLevel as CustomBeatmapLevel;
                if (customBeatmapLevel != null)
                {
                    CustomDifficultyBeatmap customDifficultyBeatmap = difficultyBeatmap as CustomDifficultyBeatmap;
                    if (customDifficultyBeatmap != null)
                    {
                        beatmapOverrideColorScheme = customBeatmapLevel.GetBeatmapLevelColorScheme(customDifficultyBeatmap.beatmapColorSchemeIdx);
                    }
                }

                MenuTransitionsHelper _menuSceneSetupData = Resources.FindObjectsOfTypeAll<MenuTransitionsHelper>().First();
                _menuSceneSetupData.StartStandardLevel(
                    "Solo",
                    difficultyBeatmap,
                    loadedLevel,
                    overrideEnvironmentSettings,
                    colorScheme,
                    beatmapOverrideColorScheme,
                    gameplayModifiers ?? new GameplayModifiers(),
                    playerSettings ?? new PlayerSpecificSettings(),
                    null,
                    "Menu",
                    false,
                    false,  /* TODO: start paused? Worth looking into to replace the old hacky function */
                    null,
                    (standardLevelScenesTransitionSetupData, results) => songFinishedCallback?.Invoke(standardLevelScenesTransitionSetupData, results),
                    (levelScenesTransitionSetupData, results) => songRestartedCallback?.Invoke(levelScenesTransitionSetupData, results)
                );
            };

            if ((level is PreviewBeatmapLevelSO && await HasDLCLevel(level.levelID)) || level is CustomPreviewBeatmapLevel)
            {
                Logger.Debug("Loading DLC/Custom level...");
                var result = await GetLevelFromPreview(level);
                if (result != null && !(result?.isError == true))
                {
                    SongLoaded(result?.beatmapLevel);
                }
            }
            else if (level is BeatmapLevelSO)
            {
                Logger.Debug("Reading OST data without songloader...");
                SongLoaded(level as IBeatmapLevel);
            }
            else
            {
                Logger.Debug($"Skipping unowned DLC ({level.songName})");
            }
        }

        public static async Task<IBeatmapLevel> LoadSong(string levelId)
        {
            IPreviewBeatmapLevel level = GetLevelById(levelId);

            // The level list can be out of date if a SongCore refresh failed
            if (level == null)
            {
                Logger.Warning($"Could not find {levelId} in the level list");
                return null;
            }

            // Load IBeatmapLevel
            if (level is PreviewBeatmapLevelSO || level is CustomPreviewBeatmapLevel)
            {
                if (level is PreviewBeatmapLevelSO)
                {
                    if (!await HasDLCLevel(level.levelID))
                    {
                        // In the case of unowned DLC, just bail out and do nothing
                        return null;
                    }
                }

                var result = await GetLevelFromPreview(level);
                if (result != null && !(result?.isError == true))
                {
                    return result?.beatmapLevel;
                }
            }
            else if (level is BeatmapLevelSO)
            {
                return level as IBeatmapLevel;
            }
            return null;
        }

        public static int ComputeMaxMultipliedScoreForBeatmap(IReadonlyBeatmapData beatmapData, bool filterByColorType = false, ColorType colorType = ColorType.ColorA)
        {
            ScoreMultiplierCounter scoreMultiplierCounter = new ScoreMultiplierCounter();
            IEnumerable<NoteData> beatmapDataItems = beatmapData.GetBeatmapDataItems<NoteData>(0);
            IEnumerable<SliderData> beatmapDataItems2 = beatmapData.GetBeatmapDataItems<SliderData>(0);

            List<MaxScoreCounterElement> list = new List<MaxScoreCounterElement>(1000);
            foreach (NoteData item in beatmapDataItems)
            {
                if (item.scoringType != NoteData.ScoringType.Ignore && item.scoringType != NoteData.ScoringType.NoScore &&
                    !(filterByColorType && item.colorType == colorType))
                {
                    list.Add(new MaxScoreCounterElement(item.scoringType, item.time));
                }
            }
            foreach (SliderData item2 in beatmapDataItems2)
            {
                if (item2.sliderType == SliderData.Type.Burst)
                {
                    for (int i = 1; i < item2.sliceCount; i++)
                    {
                        float t = (float)i / (float)(item2.sliceCount - 1);
                        list.Add(new MaxScoreCounterElement(NoteData.ScoringType.BurstSliderElement, Mathf.LerpUnclamped(item2.time, item2.tailTime, t)));
                    }
                }
            }
            list.Sort();
            int num = 0;
            scoreMultiplierCounter.Reset();
            foreach (MaxScoreCounterElement item3 in list)
            {
                scoreMultiplierCounter.ProcessMultiplierEvent(ScoreMultiplierCounter.MultiplierEventType.Positive);
                num += item3.noteScoreDefinition.maxCutScore * scoreMultiplierCounter.multiplier;
            }
            return num;
        }

        public static int GetModifiedScoreForGameplayModifiersScoreMultiplier(int multipliedScore, float gameplayModifiersScoreMultiplier)
        {
            return Mathf.FloorToInt((float)multipliedScore * gameplayModifiersScoreMultiplier);
        }

        // This class became private in 1.34.2. This is the easiest fix, heh.
        private class MaxScoreCounterElement : IComparable<MaxScoreCounterElement>
        {
            public readonly NoteScoreDefinition noteScoreDefinition;

            private readonly float time;

            public MaxScoreCounterElement(NoteData.ScoringType scoringType, float time)
            {
                this.time = time;
                noteScoreDefinition = GetNoteScoreDefinition(scoringType);
            }

            public int CompareTo(MaxScoreCounterElement other)
            {
                float num = time;
                int num2 = num.CompareTo(other.time);
                if (num2 == 0)
                {
                    return noteScoreDefinition.executionOrder.CompareTo(other.noteScoreDefinition.executionOrder);
                }
                return num2;
            }
        }
    }
}
