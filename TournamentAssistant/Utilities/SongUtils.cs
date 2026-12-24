using SongCore;
using System;
using System.Collections.Generic;
using UnityEngine;
using static ScoreModel;

#if BS_1_39_1_OR_NEWER
using PlayableLevel = BeatmapLevel;
#else
using PlayableLevel = IPreviewBeatmapLevel;
#endif

// SongUtils is split by the game's level API, since 1.39.1 dropped IPreviewBeatmapLevel, IBeatmapLevel and IDifficultyBeatmap:
//   SongUtils.cs                     - everything that's the same on every game version
//   SongUtils.BeatmapLevel.cs        - level lookup and playing on 1.39.1 and newer (BeatmapLevel / BeatmapKey)
//   SongUtils.PreviewBeatmapLevel.cs - level lookup and playing before 1.39.1 (IPreviewBeatmapLevel / IDifficultyBeatmap)
namespace TournamentAssistant.Utilities
{
    public partial class SongUtils
    {
        private static BeatmapLevelsModel _beatmapLevelsModel;

        public static List<PlayableLevel> masterLevelList;

        // index of masterLevelList by level id (case-insensitive), swapped as a whole on refresh
        private static Dictionary<string, PlayableLevel> levelsById = new(StringComparer.OrdinalIgnoreCase);

        public static PlayableLevel GetLevelById(string levelId)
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

#if BS_1_40_8_OR_NEWER
        private const NoteData.ScoringType ChainLinkScoringType = NoteData.ScoringType.ChainLink;
#else
        private const NoteData.ScoringType ChainLinkScoringType = NoteData.ScoringType.BurstSliderElement;
#endif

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
                        list.Add(new MaxScoreCounterElement(ChainLinkScoringType, Mathf.LerpUnclamped(item2.time, item2.tailTime, t)));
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

#if BS_1_34_2_OR_NEWER
        // ScoreModel.MaxScoreCounterElement became private in 1.34.2. This is the easiest fix, heh.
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
#endif
    }
}
