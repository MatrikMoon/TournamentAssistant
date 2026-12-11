#pragma warning disable CS0649
#pragma warning disable IDE0044
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.ViewControllers;
using HMUI;
using TournamentAssistantShared.Utilities;
using IPA.Utilities.Async;
#if BS_1_39_1_OR_NEWER
using BGLib.Polyglot;
using SelectedBeatmapLevel = BeatmapLevel;
#else
using Polyglot;
using SelectedBeatmapLevel = IBeatmapLevel;
#endif
using SongCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using TournamentAssistant.UI;
using TournamentAssistant.Utilities;
using TournamentAssistantShared.Models;
using UnityEngine;
using UnityEngine.UI;

namespace TournamentAssistant.UI.ViewControllers
{
    internal class SongDetail : BSMLAutomaticViewController
    {
#if BS_1_39_1_OR_NEWER
        public event Action<BeatmapKey> KeyChanged;
        public event Action<BeatmapKey, BeatmapLevel> PlayPressed;
        public event Action<BeatmapKey, BeatmapLevel> PracticePressed;
#else
        public event Action<IDifficultyBeatmap> DifficultyBeatmapChanged;
        public event Action<IBeatmapLevel, BeatmapCharacteristicSO, BeatmapDifficulty> PlayPressed;
        public event Action<IBeatmapLevel, BeatmapCharacteristicSO, BeatmapDifficulty> PracticePressed;
#endif

        public bool DisableCharacteristicControl { get; set; }
        public bool DisableDifficultyControl { get; set; }

        private bool _disablePlayButton = false;
        public bool DisablePlayButton { 
            get {
                return _disablePlayButton;
            }

            set {
                _disablePlayButton = value;

                buttonsRect?.gameObject.SetActive(!value);
            }
        }

        private SelectedBeatmapLevel _selectedLevel;
#if BS_1_39_1_OR_NEWER
        private BeatmapKey? _selectedKey;
        private BeatmapDifficulty SelectedDifficulty => _selectedKey?.difficulty ?? BeatmapDifficulty.ExpertPlus;
        private BeatmapCharacteristicSO SelectedCharacteristic => _selectedKey?.beatmapCharacteristic;
#else
        private IDifficultyBeatmap _selectedDifficultyBeatmap;
        private BeatmapDifficulty SelectedDifficulty => _selectedDifficultyBeatmap?.difficulty ?? BeatmapDifficulty.ExpertPlus;
        private BeatmapCharacteristicSO SelectedCharacteristic => _selectedDifficultyBeatmap?.parentDifficultyBeatmapSet.beatmapCharacteristic;
#endif
        private BeatmapDifficulty[] _availableDifficulties = Array.Empty<BeatmapDifficulty>();
        private CancellationTokenSource statsCancellation;

        private PlayerDataModel _playerDataModel;
        private List<BeatmapCharacteristicSO> _beatmapCharacteristics = new();
        private CancellationTokenSource cancellationToken;

        // bumped on song/difficulty change so stale async loads don't overwrite the current one
        private int contentVersion;

        [UIComponent("level-details-rect")]
        public RectTransform levelDetailsRect;

        [UIComponent("saber-warning-text")]
        public TextMeshProUGUI saberWarningText;
        [UIComponent("song-name-text")]
        public TextMeshProUGUI songNameText;
        [UIComponent("duration-text")]
        public TextMeshProUGUI durationText;
        [UIComponent("bpm-text")]
        public TextMeshProUGUI bpmText;
        [UIComponent("nps-text")]
        public TextMeshProUGUI npsText;
        [UIComponent("notes-count-text")]
        public TextMeshProUGUI notesCountText;
        [UIComponent("obstacles-count-text")]
        public TextMeshProUGUI obstaclesCountText;
        [UIComponent("bombs-count-text")]
        public TextMeshProUGUI bombsCountText;
        [UIComponent("njs-text")]
        public TextMeshProUGUI njsText;
        [UIComponent("jump-distance-text")]
        public TextMeshProUGUI jumpDistanceText;

        [UIComponent("level-cover-image")]
        public RawImage levelCoverImage;

        [UIComponent("controls-rect")]
        public RectTransform controlsRect;
        [UIComponent("characteristic-control-blocker")]
        public RawImage charactertisticControlBlocker;
        [UIComponent("characteristic-control")]
        public IconSegmentedControl characteristicControl;
        [UIComponent("difficulty-control-blocker")]
        public RawImage difficultyControlBlocker;
        [UIComponent("difficulty-control")]
        public TextSegmentedControl difficultyControl;

        [UIComponent("play-button")]
        public Button playButton;
        [UIComponent("practice-button")]
        public Button practiceButton;

        [UIComponent("buttons-rect")]
        public RectTransform buttonsRect;

        protected override void DidActivate(bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling)
        {
            base.DidActivate(firstActivation, addedToHierarchy, screenSystemEnabling);
        }

        [UIAction("#post-parse")]
        public void SetupViewController()
        {
            _playerDataModel = Resources.FindObjectsOfTypeAll<PlayerDataModel>().First();
            SaberSharingWarning.Attach(this, saberWarningText);
            levelCoverImage.color = new Color(0.5f, 0.5f, 0.5f, 0.5f);
            charactertisticControlBlocker.color = new Color(1f, 1f, 1f, 0f);
            //charactertisticControlBlocker.material = Resources.FindObjectsOfTypeAll<Material>().FirstOrDefault(x => x.name == "UINoGlow");
            difficultyControlBlocker.color = new Color(1f, 1f, 1f, 0f);
            //difficultyControlBlocker.material = Resources.FindObjectsOfTypeAll<Material>().FirstOrDefault(x => x.name == "UINoGlow");
            cancellationToken = new CancellationTokenSource();

            levelDetailsRect.gameObject.AddComponent<Mask>();
            Image maskImage = levelDetailsRect.gameObject.AddComponent<Image>();
            maskImage.material = new Material(Resources.FindObjectsOfTypeAll<Material>().Where(m => m.name == "UINoGlow").First());
            maskImage.sprite = Resources.FindObjectsOfTypeAll<Sprite>().First(x => x.name == "RoundRectPanel");
            maskImage.type = Image.Type.Sliced;
            maskImage.color = new Color(0f, 0f, 0f, 0.25f);
        }

        private void SetControlData(BeatmapCharacteristicSO selectedBeatmapCharacteristic)
        {
            _beatmapCharacteristics.Clear();
#if BS_1_39_1_OR_NEWER
            var characteristics = _selectedLevel.GetCharacteristics();
#else
            var characteristics = _selectedLevel.beatmapLevelData.difficultyBeatmapSets.Select(x => x.beatmapCharacteristic);
#endif
            // A modern BeatmapKey is one difficulty, not one characteristic.
            _beatmapCharacteristics.AddRange(characteristics.Distinct().OrderBy(x => x.sortingOrder));
            characteristicControl.SetData(_beatmapCharacteristics.Select(x =>
                new IconSegmentedControl.DataItem(x.icon, Localization.Get(x.descriptionLocalizationKey))).ToArray());
            var index = Math.Max(0, _beatmapCharacteristics.IndexOf(selectedBeatmapCharacteristic));
            characteristicControl.SelectCellWithNumber(index);
            SetSelectedCharacteristic(null, index);
        }

        // Called on the Unity main thread. Each selection owns its async result.
        public void UpdateContent()
        {
            statsCancellation?.Cancel();
            statsCancellation?.Dispose();
            statsCancellation = new CancellationTokenSource();
            var token = statsCancellation.Token;
            var version = ++contentVersion;
            ResetStats();
            if (_selectedLevel == null) return;

            var level = _selectedLevel;
            songNameText.text = level.songName;
            SetDuration(level.songDuration);
            bpmText.text = Mathf.RoundToInt(level.beatsPerMinute).ToString();
#if BS_1_39_1_OR_NEWER
            if (_selectedKey is not BeatmapKey key) return;
            var basicData = level.GetDifficultyBeatmapData(key.beatmapCharacteristic, key.difficulty);
            if (basicData == null) return;
            SetJumpInfo(basicData.noteJumpMovementSpeed, basicData.noteJumpStartBeatOffset);
            if (level.hasPrecalculatedData)
            {
                SetStats(basicData.notesCount, basicData.obstaclesCount, basicData.bombsCount, level.songDuration);
            }
            else
            {
                LoadBeatmapStats(level, key, version, token);
            }
#else
            var difficultyBeatmap = _selectedDifficultyBeatmap;
            if (difficultyBeatmap == null) return;
            var audioClip = level.beatmapLevelData?.audioClip;
            var duration = audioClip != null ? audioClip.length : level.songDuration;
            SetDuration(duration);
            SetJumpInfo(difficultyBeatmap.noteJumpMovementSpeed, difficultyBeatmap.noteJumpStartBeatOffset);
            LoadBeatmapStats(difficultyBeatmap, duration, version, token);
#endif
        }

        private void ResetStats()
        {
            npsText.text = notesCountText.text = obstaclesCountText.text = bombsCountText.text = "--";
            njsText.text = jumpDistanceText.text = "--";
        }

        private void SetDuration(float duration)
        {
            if (duration <= 0 || float.IsNaN(duration) || float.IsInfinity(duration))
            {
                durationText.text = "--";
                return;
            }
#if BS_1_34_2_OR_NEWER
            var time = TimeSpan.FromSeconds(duration);
            durationText.text = time.ToString(time.Hours > 0 ? @"hh\:mm\:ss"
                : time.Minutes > 0 ? @"mm\:ss" : @"ss");
#else
            durationText.text = duration.MinSecDurationText();
#endif
        }

        private void SetStats(int notes, int walls, int bombs, float duration)
        {
            notesCountText.text = notes.ToString();
            obstaclesCountText.text = walls.ToString();
            bombsCountText.text = bombs.ToString();
            npsText.text = duration > 0 && !float.IsInfinity(duration) && !float.IsNaN(duration)
                ? (notes / duration).ToString("0.00") : "--";
            SetDuration(duration);
        }

        private void SetJumpInfo(float njs, float offset)
        {
#if BS_1_40_8_OR_NEWER
            if (njs <= 0) njs = BeatmapDifficultyMethods.NoteJumpMovementSpeed(SelectedDifficulty, 0f, false);
#else
            if (njs <= 0) njs = BeatmapDifficultyMethods.NoteJumpMovementSpeed(SelectedDifficulty);
#endif
            njsText.text = njs.ToString("0.0#");
            jumpDistanceText.text = _selectedLevel.beatsPerMinute > 0
                ? SongUtils.GetJumpDistance(_selectedLevel.beatsPerMinute, njs, offset).ToString("0.0#") : "--";
        }

#if BS_1_39_1_OR_NEWER
        private async void LoadBeatmapStats(BeatmapLevel level, BeatmapKey key, int version, CancellationToken token)
        {
            try
            {
                // Match StandardLevelDetailView: custom-map metadata contains zero counts.
                // Its injected loaders also cover OST/DLC entitlement and data versions.
                var nativeView = Resources.FindObjectsOfTypeAll<StandardLevelDetailView>()
                    .FirstOrDefault(x => x.GetField<BeatmapLevelsModel>("_beatmapLevelsModel") != null);
                if (nativeView == null) throw new InvalidOperationException("The game map-data loaders are not available");
                var levels = nativeView.GetField<BeatmapLevelsModel>("_beatmapLevelsModel");
                var entitlements = nativeView.GetField<BeatmapLevelsEntitlementModel>("_beatmapLevelsEntitlementModel");
                var dataLoader = nativeView.GetField<BeatmapDataLoader>("_beatmapDataLoader");
                var audioLoader = nativeView.GetField<AudioClipAsyncLoader>("_audioClipAsyncLoader");
                var dataVersion = await entitlements.GetLevelDataVersionAsync(key.levelId, token);
                token.ThrowIfCancellationRequested();
                var result = await levels.LoadBeatmapLevelDataAsync(key.levelId, dataVersion, token);
                token.ThrowIfCancellationRequested();
                if (result.isError || result.beatmapLevelData == null)
                    throw new InvalidOperationException("The selected beatmap data could not be loaded");

                var info = await dataLoader.LoadBasicBeatmapDataAsync(result.beatmapLevelData, key);
                token.ThrowIfCancellationRequested();
                if (info == null) throw new InvalidOperationException("The selected difficulty has no beatmap data");

                var duration = level.songDuration;
                var clip = await audioLoader.LoadSong(result.beatmapLevelData);
                try
                {
                    if (clip != null) duration = clip.length;
                }
                finally
                {
                    if (clip != null) audioLoader.UnloadSong(result.beatmapLevelData);
                }
                await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
                {
                    if (this && !token.IsCancellationRequested && version == contentVersion)
                        SetStats(info.cuttableNotesCount, info.obstaclesCount, info.bombsCount, duration);
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                TournamentAssistantShared.Logger.Error($"Failed to load beatmap info for {key.levelId}: {e.Message}");
            }
        }
#else
        private async void LoadBeatmapStats(IDifficultyBeatmap beatmap, float duration, int version, CancellationToken token)
        {
            try
            {
                var info = await beatmap.GetBeatmapDataBasicInfoAsync();
                await UnityMainThreadTaskScheduler.Factory.StartNew(() =>
                {
                    if (this && !token.IsCancellationRequested && version == contentVersion && info != null)
                        SetStats(info.cuttableNotesCount, info.obstaclesCount, info.bombsCount, duration);
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                TournamentAssistantShared.Logger.Error($"Failed to load beatmap info for {beatmap.level.levelID}: {e.Message}");
            }
        }
#endif

#if BS_1_39_1_OR_NEWER
        public void SetSelectedSong(Map map)
        {
            var selectedLevel = SongUtils.GetLevelById(map.GameplayParameters.Beatmap.LevelId);
#else
        public void SetSelectedSong(IBeatmapLevel selectedLevel, Map map)
        {
#endif
            statsCancellation?.Cancel();
            cancellationToken?.Cancel();
            ++contentVersion;
            _availableDifficulties = Array.Empty<BeatmapDifficulty>();
#if BS_1_39_1_OR_NEWER
            _selectedKey = null;
#else
            _selectedDifficultyBeatmap = null;
#endif
            _selectedLevel = selectedLevel;
            ResetStats();
            levelCoverImage.texture = null;
            buttonsRect.gameObject.SetActive(!DisablePlayButton && selectedLevel != null);
            controlsRect.gameObject.SetActive(selectedLevel != null);
            charactertisticControlBlocker.gameObject.SetActive(DisableCharacteristicControl);
            difficultyControlBlocker.gameObject.SetActive(DisableDifficultyControl);
            if (selectedLevel == null)
            {
                cancellationToken?.Cancel();
                songNameText.text = map.GameplayParameters.Beatmap.Name ?? "Map unavailable";
                durationText.text = bpmText.text = "--";
                UpdateContent();
                return;
            }
            var characteristic = map.GameplayParameters.Beatmap.Characteristic?.SerializedName;
            var difficulty = (BeatmapDifficulty)map.GameplayParameters.Beatmap.Difficulty;
#if BS_1_39_1_OR_NEWER
            _selectedKey = SongUtils.GetClosestDifficultyPreferLower(selectedLevel, difficulty, characteristic);
#else
            _selectedDifficultyBeatmap = SongUtils.GetClosestDifficultyPreferLower(selectedLevel, difficulty, characteristic);
#endif
            SetControlData(SelectedCharacteristic);
            LoadCoverImage(selectedLevel);
        }

        private async void LoadCoverImage(SelectedBeatmapLevel beatmapLevel)
        {
            // cancel previous cover load so it can't overwrite the current one
            cancellationToken?.Cancel();
            cancellationToken?.Dispose();
            cancellationToken = new CancellationTokenSource();
            var token = cancellationToken.Token;

            try
            {
#if BS_1_39_1_OR_NEWER
                var coverImage = await beatmapLevel.previewMediaData.GetCoverSpriteAsync();
#else
                var coverImage = await beatmapLevel.GetCoverImageAsync(token);
#endif
                if (!this || token.IsCancellationRequested || coverImage == null)
                {
                    return;
                }

                levelCoverImage.texture = coverImage.texture;
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                TournamentAssistantShared.Logger.Error($"Failed to load cover for {beatmapLevel.levelID}: {e.Message}");
            }
        }

        public void SetSelectedCharacteristic(string serializedName)
        {
            if (_beatmapCharacteristics.Count == 0)
            {
                TournamentAssistantShared.Logger.Error($"Unable to select characteristic '{serializedName}' because there are no available characteristics");
                return;
            }

            var characteristicIndex = _beatmapCharacteristics.FindIndex(x => x.serializedName == serializedName);
            if (characteristicIndex < 0 || characteristicIndex >= _beatmapCharacteristics.Count)
            {
                TournamentAssistantShared.Logger.Error($"Unable to select characteristic '{serializedName}' because it is not available");
                return;
            }

            characteristicControl.SelectCellWithNumber(characteristicIndex);
            SetSelectedCharacteristic(null, characteristicIndex);
        }

        [UIAction("characteristic-selected")]
        public void SetSelectedCharacteristic(IconSegmentedControl _, int index)
        {
            if (_beatmapCharacteristics.Count == 0)
            {
                TournamentAssistantShared.Logger.Error($"Unable to select characteristic index {index} because there are no available characteristics");
                return;
            }

            if (index < 0 || index >= _beatmapCharacteristics.Count)
            {
                TournamentAssistantShared.Logger.Error($"Unable to select characteristic index {index} because it is outside available characteristic count {_beatmapCharacteristics.Count}");
                return;
            }

            var characteristic = _beatmapCharacteristics[index];
#if BS_1_39_1_OR_NEWER
            _availableDifficulties = _selectedLevel.GetDifficulties(characteristic).OrderBy(x => x).ToArray();
            var closest = _selectedKey is BeatmapKey current && current.beatmapCharacteristic == characteristic
                ? current : SongUtils.GetClosestDifficultyPreferLower(_selectedLevel,
                    _playerDataModel.playerData.lastSelectedBeatmapDifficulty, characteristic.serializedName);
            var desiredDifficulty = closest.difficulty;
#else
            _availableDifficulties = _selectedLevel.beatmapLevelData.GetDifficultyBeatmapSet(characteristic)
                .difficultyBeatmaps.Select(x => x.difficulty).OrderBy(x => x).ToArray();
            var closest = SelectedCharacteristic == characteristic ? _selectedDifficultyBeatmap
                : SongUtils.GetClosestDifficultyPreferLower(_selectedLevel,
                    _playerDataModel.playerData.lastSelectedBeatmapDifficulty, characteristic.serializedName);
            var desiredDifficulty = closest.difficulty;
#endif
            _playerDataModel.playerData.SetLastSelectedBeatmapCharacteristic(characteristic);
#if BS_1_40_8_OR_NEWER
            var extraData = Collections.GetCustomLevelSongData(_selectedLevel.levelID);
#else
            var extraData = Collections.RetrieveExtraSongData(Collections.hashForLevelID(_selectedLevel.levelID));
#endif
            var labels = _availableDifficulties.Select(difficulty =>
            {
                var custom = extraData?._difficulties.FirstOrDefault(x => x._difficulty == difficulty &&
                    (x._beatmapCharacteristicName == characteristic.serializedName ||
                     x._beatmapCharacteristicName == characteristic.characteristicNameLocalizationKey));
                return !string.IsNullOrEmpty(custom?._difficultyLabel)
                    ? custom._difficultyLabel : difficulty.ToString().Replace("Plus", "+");
            }).ToArray();
            difficultyControl.SetTexts(labels);
            var difficultyIndex = Array.IndexOf(_availableDifficulties, desiredDifficulty);
            if (difficultyIndex < 0) return;
            difficultyControl.SelectCellWithNumber(difficultyIndex);
            SetSelectedDifficulty(null, difficultyIndex);
        }

        public void SetSelectedDifficulty(int difficulty)
        {
            var index = Array.IndexOf(_availableDifficulties, (BeatmapDifficulty)difficulty);
            if (index < 0) return;
            difficultyControl.SelectCellWithNumber(index);
            SetSelectedDifficulty(null, index);
        }

        [UIAction("difficulty-selected")]
        public void SetSelectedDifficulty(TextSegmentedControl _, int index)
        {
            if (_selectedLevel == null || index < 0 || index >= _availableDifficulties.Length) return;
            var characteristic = _playerDataModel.playerData.lastSelectedBeatmapCharacteristic;
            var difficulty = _availableDifficulties[index];
#if BS_1_39_1_OR_NEWER
            var key = new BeatmapKey(_selectedLevel.levelID, characteristic, difficulty);
            _selectedKey = key;
            var canPlay = !key.levelId.StartsWith("custom_level_") || SongUtils.HasRequirements(key);
#else
            _selectedDifficultyBeatmap = _selectedLevel.beatmapLevelData.GetDifficultyBeatmap(characteristic, difficulty);
            var canPlay = _selectedDifficultyBeatmap is not CustomDifficultyBeatmap || SongUtils.HasRequirements(_selectedDifficultyBeatmap);
#endif
            playButton.interactable = canPlay;
            practiceButton.interactable = canPlay;
            _playerDataModel.playerData.SetLastSelectedBeatmapDifficulty(difficulty);
            UpdateContent();
#if BS_1_39_1_OR_NEWER
            KeyChanged?.Invoke(_selectedKey.Value);
#else
            DifficultyBeatmapChanged?.Invoke(_selectedDifficultyBeatmap);
#endif
        }

        [UIAction("play-pressed")]
        public void PlayClicked()
        {
#if BS_1_39_1_OR_NEWER
            if (_selectedLevel != null && _selectedKey.HasValue) PlayPressed?.Invoke(_selectedKey.Value, _selectedLevel);
#else
            if (_selectedDifficultyBeatmap != null) PlayPressed?.Invoke(_selectedLevel, SelectedCharacteristic, SelectedDifficulty);
#endif
        }

        [UIAction("practice-pressed")]
        public void PracticeClicked()
        {
#if BS_1_39_1_OR_NEWER
            if (_selectedLevel != null && _selectedKey.HasValue) PracticePressed?.Invoke(_selectedKey.Value, _selectedLevel);
#else
            if (_selectedDifficultyBeatmap != null) PracticePressed?.Invoke(_selectedLevel, SelectedCharacteristic, SelectedDifficulty);
#endif
        }
    }
}
