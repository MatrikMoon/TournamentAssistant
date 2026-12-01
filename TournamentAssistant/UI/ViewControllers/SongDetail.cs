#pragma warning disable CS0649
#pragma warning disable IDE0044
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.ViewControllers;
using HMUI;
using IPA.Utilities.Async;
using Polyglot;
using SongCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using TournamentAssistant.Utilities;
using TournamentAssistantShared.Models;
using UnityEngine;
using UnityEngine.UI;

namespace TournamentAssistant.UI.ViewControllers
{
    internal class SongDetail : BSMLAutomaticViewController
    {
        public event Action<IDifficultyBeatmap> DifficultyBeatmapChanged;
        public event Action<IBeatmapLevel, BeatmapCharacteristicSO, BeatmapDifficulty> PlayPressed;
        public event Action<IBeatmapLevel, BeatmapCharacteristicSO, BeatmapDifficulty> PracticePressed;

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

        private IBeatmapLevel _selectedLevel;
        private IDifficultyBeatmap _selectedDifficultyBeatmap;

        private BeatmapDifficulty SelectedDifficulty { get { return _selectedDifficultyBeatmap?.difficulty ?? BeatmapDifficulty.ExpertPlus; } }
        private BeatmapCharacteristicSO SelectedCharacteristic { get { return _selectedDifficultyBeatmap?.parentDifficultyBeatmapSet.beatmapCharacteristic; } }

        private PlayerDataModel _playerDataModel;
        private List<BeatmapCharacteristicSO> _beatmapCharacteristics = new();
        private CancellationTokenSource cancellationToken;

        // bumped on song/difficulty change so stale async loads don't overwrite the current one
        private int contentVersion;

        [UIComponent("level-details-rect")]
        public RectTransform levelDetailsRect;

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

        public void SetControlData(IDifficultyBeatmapSet[] difficultyBeatmapSets, BeatmapCharacteristicSO selectedBeatmapCharacteristic)
        {
            _beatmapCharacteristics.Clear();
            var beatmapSetList = new List<IDifficultyBeatmapSet>(difficultyBeatmapSets);
            beatmapSetList.Sort((IDifficultyBeatmapSet a, IDifficultyBeatmapSet b) => a.beatmapCharacteristic.sortingOrder.CompareTo(b.beatmapCharacteristic.sortingOrder));
            _beatmapCharacteristics.AddRange(beatmapSetList.Select(x => x.beatmapCharacteristic));

            var itemArray = beatmapSetList.Select(beatmapSet => new IconSegmentedControl.DataItem(beatmapSet.beatmapCharacteristic.icon, Localization.Get(beatmapSet.beatmapCharacteristic.descriptionLocalizationKey))).ToArray();
            var selectedIndex = Math.Max(0, beatmapSetList.FindIndex(x => x.beatmapCharacteristic == selectedBeatmapCharacteristic));

            characteristicControl.SetData(itemArray);
            characteristicControl.SelectCellWithNumber(selectedIndex);
            SetSelectedCharacteristic(null, selectedIndex);
        }

        // main thread only
        public void UpdateContent()
        {
            if (_selectedLevel == null)
            {
                return;
            }

            var level = _selectedLevel;
            var difficultyBeatmap = _selectedDifficultyBeatmap;
            var version = ++contentVersion;

            var audioClip = level.beatmapLevelData?.audioClip;
            var duration = audioClip != null ? audioClip.length : level.songDuration;

            songNameText.text = level.songName;
            durationText.text = duration.MinSecDurationText();
            bpmText.text = Mathf.RoundToInt(level.beatsPerMinute).ToString();

            npsText.text = "--";
            njsText.text = "--";
            jumpDistanceText.text = "--";
            notesCountText.text = "--";
            obstaclesCountText.text = "--";
            bombsCountText.text = "--";

            if (difficultyBeatmap == null)
            {
                return;
            }

            var njs = difficultyBeatmap.noteJumpMovementSpeed != 0
                ? difficultyBeatmap.noteJumpMovementSpeed
                : BeatmapDifficultyMethods.NoteJumpMovementSpeed(difficultyBeatmap.difficulty);
            var jumpDistance = SongUtils.GetJumpDistance(level.beatsPerMinute, njs, difficultyBeatmap.noteJumpStartBeatOffset);
            njsText.text = njs.ToString("0.0#");
            jumpDistanceText.text = jumpDistance.ToString("0.0#");

            LoadBeatmapStats(difficultyBeatmap, duration, version);
        }

        private async void LoadBeatmapStats(IDifficultyBeatmap difficultyBeatmap, float duration, int version)
        {
            try
            {
                var beatmapData = await difficultyBeatmap.GetBeatmapDataBasicInfoAsync();

                if (version != contentVersion || beatmapData == null)
                {
                    return;
                }

                npsText.text = duration > 0 ? (beatmapData.cuttableNotesCount / duration).ToString("0.00") : "--";
                notesCountText.text = beatmapData.cuttableNotesCount.ToString();
                obstaclesCountText.text = beatmapData.obstaclesCount.ToString();
                bombsCountText.text = beatmapData.bombsCount.ToString();
            }
            catch (Exception e)
            {
                TournamentAssistantShared.Logger.Error($"Failed to load beatmap info for {difficultyBeatmap.level.levelID}: {e.Message}");
            }
        }

        // selectedLevel for the level data, map for desired characteristic and difficulty
        public void SetSelectedSong(IBeatmapLevel selectedLevel, Map map)
        {
            buttonsRect.gameObject.SetActive(!DisablePlayButton);

            _selectedLevel = selectedLevel;
            controlsRect.gameObject.SetActive(true);
            charactertisticControlBlocker.gameObject.SetActive(DisableCharacteristicControl);
            difficultyControlBlocker.gameObject.SetActive(DisableDifficultyControl);

            SetBeatmapLevel(_selectedLevel, map.GameplayParameters.Beatmap.Characteristic.SerializedName, map.GameplayParameters.Beatmap.Difficulty);
        }

        private void SetBeatmapLevel(IBeatmapLevel beatmapLevel, string preferredCharacteristic = null, int? preferredDifficulty = null)
        {
            if (preferredCharacteristic != null && preferredDifficulty != null)
            {
                _selectedDifficultyBeatmap = SongUtils.GetClosestDifficultyPreferLower(beatmapLevel, (BeatmapDifficulty)preferredDifficulty.Value, preferredCharacteristic);
            }
            else if (beatmapLevel.beatmapLevelData.difficultyBeatmapSets.Any(x => x.beatmapCharacteristic == _playerDataModel.playerData.lastSelectedBeatmapCharacteristic))
            {
                _selectedDifficultyBeatmap = SongUtils.GetClosestDifficultyPreferLower(beatmapLevel, _playerDataModel.playerData.lastSelectedBeatmapDifficulty, _playerDataModel.playerData.lastSelectedBeatmapCharacteristic.serializedName);
            }
            else if (beatmapLevel.beatmapLevelData.difficultyBeatmapSets.Count > 0)
            {
                _selectedDifficultyBeatmap = SongUtils.GetClosestDifficultyPreferLower(beatmapLevel, _playerDataModel.playerData.lastSelectedBeatmapDifficulty, beatmapLevel.beatmapLevelData.difficultyBeatmapSets[0].beatmapCharacteristic.serializedName);
            }

            UpdateContent();

            _playerDataModel.playerData.SetLastSelectedBeatmapCharacteristic(_selectedDifficultyBeatmap.parentDifficultyBeatmapSet.beatmapCharacteristic);
            _playerDataModel.playerData.SetLastSelectedBeatmapDifficulty(_selectedDifficultyBeatmap.difficulty);

            SetControlData(_selectedLevel.beatmapLevelData.difficultyBeatmapSets.ToArray(), _playerDataModel.playerData.lastSelectedBeatmapCharacteristic);

            LoadCoverImage(beatmapLevel);
        }

        private async void LoadCoverImage(IBeatmapLevel beatmapLevel)
        {
            // cancel previous cover load so it can't overwrite the current one
            cancellationToken?.Cancel();
            cancellationToken = new CancellationTokenSource();
            var token = cancellationToken.Token;

            try
            {
                var coverImage = await beatmapLevel.GetCoverImageAsync(token);
                if (token.IsCancellationRequested || coverImage == null)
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

            _playerDataModel.playerData.SetLastSelectedBeatmapCharacteristic(_beatmapCharacteristics[index]);

            var diffBeatmaps = _selectedLevel.beatmapLevelData.GetDifficultyBeatmapSet(_beatmapCharacteristics[index]).difficultyBeatmaps;
            var closestDifficulty = _selectedDifficultyBeatmap != null && _selectedDifficultyBeatmap.parentDifficultyBeatmapSet.beatmapCharacteristic == _beatmapCharacteristics[index]
                ? _selectedDifficultyBeatmap
                : SongUtils.GetClosestDifficultyPreferLower(_selectedLevel, _playerDataModel.playerData.lastSelectedBeatmapDifficulty, _beatmapCharacteristics[index].serializedName);

            var extraData = Collections.RetrieveExtraSongData(Collections.hashForLevelID(_selectedLevel.levelID));
            if (extraData != null)
            {
                string[] difficultyLabels = new string[diffBeatmaps.Count];

                var extraDifficulties = extraData._difficulties.Where(x => x._beatmapCharacteristicName == _beatmapCharacteristics[index].serializedName || x._beatmapCharacteristicName == _beatmapCharacteristics[index].characteristicNameLocalizationKey);

                for (int i = 0; i < diffBeatmaps.Count; i++)
                {
                    var customDiff = extraDifficulties.FirstOrDefault(x => x._difficulty == diffBeatmaps[i].difficulty);
                    if (customDiff != null && !string.IsNullOrEmpty(customDiff._difficultyLabel)) difficultyLabels[i] = customDiff._difficultyLabel;
                    else difficultyLabels[i] = diffBeatmaps[i].difficulty.ToString().Replace("Plus", "+");
                }

                difficultyControl.SetTexts(difficultyLabels);
            }
            else difficultyControl.SetTexts(diffBeatmaps.Select(x => x.difficulty.ToString().Replace("Plus", "+")).ToArray());

            var diffIndex = Array.FindIndex(diffBeatmaps.ToArray(), x => x.difficulty == closestDifficulty.difficulty);

            difficultyControl.SelectCellWithNumber(diffIndex);
            SetSelectedDifficulty(null, diffIndex);
        }

        public void SetSelectedDifficulty(int difficulty)
        {
            var difficultyIndex = Array.FindIndex(
                    _selectedLevel
                        .beatmapLevelData
                        .GetDifficultyBeatmapSet(
                            _playerDataModel
                                .playerData
                                .lastSelectedBeatmapCharacteristic
                        )
                        .difficultyBeatmaps.ToArray(),
                    x => x.difficulty == (BeatmapDifficulty)difficulty
                );

            if (difficultyIndex > -1)
            {
                difficultyControl.SelectCellWithNumber(difficultyIndex);
                SetSelectedDifficulty(null, difficultyIndex);
            }
        }

        [UIAction("difficulty-selected")]
        public void SetSelectedDifficulty(TextSegmentedControl _, int index)
        {
            var difficultyBeatmaps = _selectedLevel.beatmapLevelData.GetDifficultyBeatmapSet(_playerDataModel.playerData.lastSelectedBeatmapCharacteristic).difficultyBeatmaps;

            if (index >= 0 && index < difficultyBeatmaps.Count)
            {
                _selectedDifficultyBeatmap = difficultyBeatmaps[index];
                _playerDataModel.playerData.SetLastSelectedBeatmapDifficulty(_selectedDifficultyBeatmap.difficulty);

                UpdateContent();

                DifficultyBeatmapChanged?.Invoke(_selectedDifficultyBeatmap);
            }
        }

        [UIAction("play-pressed")]
        public void PlayClicked()
        {
            PlayPressed?.Invoke(_selectedLevel, SelectedCharacteristic, SelectedDifficulty);
        }

        [UIAction("practice-pressed")]
        public void PracticeClicked()
        {
            PracticePressed?.Invoke(_selectedLevel, SelectedCharacteristic, SelectedDifficulty);
        }
    }
}
