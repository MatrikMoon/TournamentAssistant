using HarmonyLib;
using IPA.Config.Data;
using IPA.Utilities;
using IPA.Utilities.Async;
using Libraries.HM.HMLib.VR;
using System;
using System.Linq;
using System.Threading.Tasks;
using TournamentAssistantShared;
using TournamentAssistantShared.Utilities;
using UnityEngine;
using UnityEngine.XR;
using Logger = TournamentAssistantShared.Logger;

namespace TournamentAssistant.UnityUtilities
{
    public class MidPlayModifiers
    {
        static readonly Harmony _harmony = new("TA:MidPlayModifiers");

        static AudioTimeSyncController _audioSyncTimeController;

        static bool _gameSceneLoaded = false;

        static bool _invertColors = false;
        static bool _invertHaptics = false;
        static bool _invertHands = false;
        static bool _disableBlueNotes = false;
        static bool _disableRedNotes = false;

        static bool _saberColorsNeedSwitching = false;
        static bool _switchingAtStartOfMap = false;
        static int _numberOfLines;

        // To aid in score calculation
        public static bool SongStartedWithoutBlueNotes { get; set; } = false;
        public static bool SongStartedWithoutRedNotes { get; set; } = false;
        public static bool NoteDisablingWasChangedMidPlay { get; set; } = false;

        public static bool InvertColors
        {
            get { return _invertColors; }
            set
            {
                if (value == _invertColors)
                {
                    return;
                }

                if (_gameSceneLoaded)
                {
                    BS_Utils.Gameplay.ScoreSubmission.DisableSubmission(Constants.NAME);
                }

                _saberColorsNeedSwitching = !_saberColorsNeedSwitching;

                if (value)
                {
                    Logger.Info($"Switching to inverted colors");
                }
                else
                {
                    Logger.Info($"Switching back to normal colors");
                }
                _invertColors = value;
            }
        }

        public static bool InvertHands
        {
            get { return _invertHands; }
            set
            {
                if (value == _invertHands)
                {
                    return;
                }

                if (_gameSceneLoaded)
                {
                    BS_Utils.Gameplay.ScoreSubmission.DisableSubmission(Constants.NAME);
                }

                if (value)
                {
                    Logger.Info($"Switching to alternate handedness");

                    Logger.Info($"Harmony patching {nameof(BeatmapObjectSpawnController)}.HandleNoteDataCallback");
                    _harmony.Patch(
                        AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleNoteDataCallback"),
                        new HarmonyMethod(AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleNoteDataCallbackPrefix_Handedness)))
                    );

                    Logger.Info($"Harmony patching {nameof(BeatmapObjectSpawnController)}.HandleObstacleDataCallback");
                    _harmony.Patch(
                        AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleObstacleDataCallback"),
                        new HarmonyMethod(AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleObstacleDataCallbackPrefix_Handedness)))
                    );

                    Logger.Info($"Harmony patching {nameof(BeatmapObjectSpawnController)}.HandleSliderDataCallback");
                    _harmony.Patch(
                        AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleSliderDataCallback"),
                        new HarmonyMethod(AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleSliderDataCallbackPrefix_Handedness)))
                    );

#if !BS_1_39_1_OR_NEWER
                    Logger.Info($"Harmony patching {nameof(BeatmapObjectSpawnController)}.HandleSpawnRotationCallback");
                    _harmony.Patch(
                        AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleSpawnRotationCallback"),
                        new HarmonyMethod(AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleSpawnRotationCallbackPrefix_Handedness)))
                    );
#endif
                }
                else
                {
                    Logger.Info($"Switching back to normal handedness");

                    Logger.Info($"Harmony unpatching {nameof(BeatmapObjectSpawnController)}.HandleNoteDataCallback");
                    _harmony.Unpatch(
                          AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleNoteDataCallback"),
                          AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleNoteDataCallbackPrefix_Handedness))
                    );

                    Logger.Info($"Harmony unpatching {nameof(BeatmapObjectSpawnController)}.HandleObstacleDataCallback");
                    _harmony.Unpatch(
                          AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleObstacleDataCallback"),
                          AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleObstacleDataCallbackPrefix_Handedness))
                    );

                    Logger.Info($"Harmony unpatching {nameof(BeatmapObjectSpawnController)}.HandleSliderDataCallback");
                    _harmony.Unpatch(
                          AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleSliderDataCallback"),
                          AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleSliderDataCallbackPrefix_Handedness))
                    );

#if !BS_1_39_1_OR_NEWER
                    Logger.Info($"Harmony unpatching {nameof(BeatmapObjectSpawnController)}.HandleSpawnRotationCallback");
                    _harmony.Unpatch(
                          AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleSpawnRotationCallback"),
                          AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleSpawnRotationCallbackPrefix_Handedness))
                    );
#endif
                }
                _invertHands = value;
            }
        }

        public static bool DisableBlueNotes
        {
            get { return _disableBlueNotes; }
            set
            {
                if (value == _disableBlueNotes)
                {
                    return;
                }

                if (_gameSceneLoaded)
                {
                    BS_Utils.Gameplay.ScoreSubmission.DisableSubmission(Constants.NAME);
                    NoteDisablingWasChangedMidPlay = true;
                }

                _disableBlueNotes = value;
            }
        }

        public static bool DisableRedNotes
        {
            get { return _disableRedNotes; }
            set
            {
                if (value == _disableRedNotes)
                {
                    return;
                }

                if (_gameSceneLoaded)
                {
                    BS_Utils.Gameplay.ScoreSubmission.DisableSubmission(Constants.NAME);
                    NoteDisablingWasChangedMidPlay = true;
                }

                _disableRedNotes = value;
            }
        }

        private static int NumberOfLines
        {
            get
            {
                if (_numberOfLines == 0)
                {
                    var _gameplayCoreInstaller = Resources.FindObjectsOfTypeAll<GameplayCoreInstaller>().First();
                    _numberOfLines = _gameplayCoreInstaller.GetField<GameplayCoreSceneSetupData>("_sceneSetupData").transformedBeatmapData.numberOfLines;
                }
                return _numberOfLines;
            }
        }

        static bool HandleNoteDataCallbackPrefix_Colors(ref NoteData noteData)
        {
            if ((_disableBlueNotes && noteData.colorType == ColorType.ColorB) ||
                (_disableRedNotes && noteData.colorType == ColorType.ColorA))
            {
                return false;
            }

            if (_invertColors)
            {
                noteData = noteData.CopyWith(colorType: noteData.colorType.Opposite());
            }

            if (_saberColorsNeedSwitching)
            {
                _saberColorsNeedSwitching = false;

                // Note the extra 50ms subtraction to ensure the sabers swap before the first switched note
                ScheduleSaberColorSwap(noteData.time);
            }
            return true;
        }

        static bool HandleSliderDataCallbackPrefix_Colors(ref SliderData sliderNoteData)
        {
            if ((_disableBlueNotes && sliderNoteData.colorType == ColorType.ColorB) ||
                (_disableRedNotes && sliderNoteData.colorType == ColorType.ColorA))
            {
                return false;
            }

            if (_invertColors)
            {
                sliderNoteData = new SliderData(
                    sliderNoteData.sliderType,
                    sliderNoteData.colorType.Opposite(),
                    sliderNoteData.hasHeadNote,
                    sliderNoteData.time,
#if BS_1_39_1_OR_NEWER
                    sliderNoteData.beat,
                    sliderNoteData.rotation,
#endif
                    sliderNoteData.headLineIndex,
                    sliderNoteData.headLineLayer,
                    sliderNoteData.headBeforeJumpLineLayer,
                    sliderNoteData.headControlPointLengthMultiplier,
                    sliderNoteData.headCutDirection,
                    sliderNoteData.headCutDirectionAngleOffset,
                    sliderNoteData.hasTailNote,
                    sliderNoteData.tailTime,
#if BS_1_39_1_OR_NEWER
                    sliderNoteData.tailRotation,
#endif
                    sliderNoteData.tailLineIndex,
                    sliderNoteData.tailLineLayer,
                    sliderNoteData.tailBeforeJumpLineLayer,
                    sliderNoteData.tailControlPointLengthMultiplier,
                    sliderNoteData.tailCutDirection,
                    sliderNoteData.tailCutDirectionAngleOffset,
                    sliderNoteData.midAnchorMode,
                    sliderNoteData.sliceCount,
                    sliderNoteData.squishAmount);
            }

            if (_saberColorsNeedSwitching)
            {
                _saberColorsNeedSwitching = false;

                // Note the extra 50ms subtraction to ensure the sabers swap before the first switched note
                ScheduleSaberColorSwap(sliderNoteData.time);
            }

            return true;
        }

        static void PlayHapticFeedback_Colors(ref XRNode node, HapticPresetSO hapticPreset)
        {
            if (_invertHaptics)
            {
                if (node == XRNode.RightHand)
                {
                    node = XRNode.LeftHand;
                }
                else if (node == XRNode.LeftHand)
                {
                    node = XRNode.RightHand;
                }
            }
        }

        static void ScheduleSaberColorSwap(float noteTime)
        {
            // clamp to >= 0 since negative values throw or wait forever
            var delay = Math.Max(0, (int)((noteTime - _audioSyncTimeController.songTime) * 1000) - 100);

            // dispatch back to main thread to touch sabers
            Task.Delay(delay).ContinueWith(t => UnityMainThreadTaskScheduler.Factory.StartNew(SwapSaberColors));
        }

        // Moon's note: if this saber Type swapping doesn't work, we can patch HandleCut and swap it there
        static void SwapSaberColors()
        {
            // Custom sabers can cause this to fail, let's not make that a death sentence
            try
            {
                _invertHaptics = !_invertHaptics;

                var saberManager = Resources.FindObjectsOfTypeAll<SaberManager>().First();

                if (saberManager != null)
                {
                    var leftSaberType = saberManager.leftSaber.GetField<SaberTypeObject>("_saberType");
                    var rightSaberType = saberManager.rightSaber.GetField<SaberTypeObject>("_saberType");

                    saberManager.leftSaber.SetField("_saberType", rightSaberType);
                    saberManager.rightSaber.SetField("_saberType", leftSaberType);

                    // First two are actual sabers, the third... I have no idea. Headset maybe?
                    foreach (var saberModelController in Resources.FindObjectsOfTypeAll<SaberModelController>().Take(2))
                    {
                        foreach (var setSaberGlowColor in saberModelController.GetField<SetSaberGlowColor[]>("_setSaberGlowColors"))
                        {
                            setSaberGlowColor.saberType = setSaberGlowColor.GetField<SaberType>("_saberType") == SaberType.SaberA ? SaberType.SaberB : SaberType.SaberA;
                        }
                    }
                }
            }
            catch { }
        }

        static void HandleNoteDataCallbackPrefix_Handedness(ref NoteData noteData)
        {
            noteData.Mirror(NumberOfLines);
        }

        static void HandleObstacleDataCallbackPrefix_Handedness(ref ObstacleData obstacleData)
        {
            obstacleData.Mirror(NumberOfLines);
        }

        static void HandleSliderDataCallbackPrefix_Handedness(ref SliderData sliderNoteData)
        {
            sliderNoteData.Mirror(NumberOfLines);
        }

#if !BS_1_39_1_OR_NEWER
        static void HandleSpawnRotationCallbackPrefix_Handedness(ref SpawnRotationBeatmapEventData beatmapEventData)
        {
            beatmapEventData.Mirror();
        }
#endif

        public static void GameSceneLoaded()
        {
            _gameSceneLoaded = true;

            _audioSyncTimeController = Resources.FindObjectsOfTypeAll<AudioTimeSyncController>().FirstOrDefault();

            // Note data color patch is handled here so that we can get the next-note time when switching back from inverted colors
            Logger.Info($"Harmony patching {nameof(BeatmapObjectSpawnController)}.HandleNoteDataCallback");
            _harmony.Patch(
                AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleNoteDataCallback"),
                new HarmonyMethod(AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleNoteDataCallbackPrefix_Colors)))
            );

            Logger.Info($"Harmony patching {nameof(BeatmapObjectSpawnController)}.HandleSliderDataCallback");
            _harmony.Patch(
                AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleSliderDataCallback"),
                new HarmonyMethod(AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleSliderDataCallbackPrefix_Colors)))
            );

#if BS_1_34_2_OR_NEWER
            Logger.Info($"Harmony patching {nameof(HapticFeedbackManager)}.PlayHapticFeedback");
            _harmony.Patch(
                AccessTools.Method(typeof(HapticFeedbackManager), "PlayHapticFeedback"),
                new HarmonyMethod(AccessTools.Method(typeof(MidPlayModifiers), nameof(PlayHapticFeedback_Colors)))
            );
#else
            Logger.Info($"Harmony patching {nameof(HapticFeedbackController)}.PlayHapticFeedback");
            _harmony.Patch(
                AccessTools.Method(typeof(HapticFeedbackController), "PlayHapticFeedback"),
                new HarmonyMethod(AccessTools.Method(typeof(MidPlayModifiers), nameof(PlayHapticFeedback_Colors)))
            );
#endif

            if (InvertColors || InvertHands || DisableBlueNotes || DisableRedNotes)
            {
                BS_Utils.Gameplay.ScoreSubmission.DisableSubmission(Constants.NAME);
            }

            SongStartedWithoutBlueNotes = DisableBlueNotes;
            SongStartedWithoutRedNotes = DisableRedNotes;

            NoteDisablingWasChangedMidPlay = false;

            // TODO: Test this
            if (InvertColors)
            {
                _invertHaptics = true;
            }
            else
            {
                _invertHaptics = false;
            }
        }

        public static void GameSceneUnloaded()
        {
            InvertColors = false;
            InvertHands = false;
            DisableBlueNotes = false;
            DisableRedNotes = false;

            _gameSceneLoaded = false; // does this need to go before or after the above?

            _numberOfLines = 0;
            _saberColorsNeedSwitching = false;
            _audioSyncTimeController = null;

            // Note data color patch is handled here so that we can get the next-note time when switching back from inverted colors
            Logger.Info($"Harmony unpatching {nameof(BeatmapObjectSpawnController)}.HandleNoteDataCallback");
            _harmony.Unpatch(
                  AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleNoteDataCallback"),
                  AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleNoteDataCallbackPrefix_Colors))
            );

            Logger.Info($"Harmony unpatching {nameof(BeatmapObjectSpawnController)}.HandleSliderDataCallback");
            _harmony.Unpatch(
                  AccessTools.Method(typeof(BeatmapObjectSpawnController), "HandleSliderDataCallback"),
                  AccessTools.Method(typeof(MidPlayModifiers), nameof(HandleSliderDataCallbackPrefix_Colors))
            );

#if BS_1_34_2_OR_NEWER
            Logger.Info($"Harmony unpatching {nameof(HapticFeedbackManager)}.PlayHapticFeedback");
            _harmony.Unpatch(
                  AccessTools.Method(typeof(HapticFeedbackManager), "PlayHapticFeedback"),
                  AccessTools.Method(typeof(MidPlayModifiers), nameof(PlayHapticFeedback_Colors))
            );
#else
            Logger.Info($"Harmony unpatching {nameof(HapticFeedbackController)}.PlayHapticFeedback");
            _harmony.Unpatch(
                  AccessTools.Method(typeof(HapticFeedbackController), "PlayHapticFeedback"),
                  AccessTools.Method(typeof(MidPlayModifiers), nameof(PlayHapticFeedback_Colors))
            );
#endif
        }
    }
}
