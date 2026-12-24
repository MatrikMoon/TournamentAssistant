using HMUI;
using TournamentAssistantShared.Utilities;
using System;
using System.Linq;
using TMPro;
using TournamentAssistant.Utilities;
using UnityEngine;
using UnityEngine.UI;
using Logger = TournamentAssistantShared.Logger;
using Object = UnityEngine.Object;

namespace TournamentAssistant.UI
{
    // The red warning shown while sharing is on. It lives on the view that shows it and follows the setting while that view is active
    internal class SaberSharingWarning : MonoBehaviour
    {
        public static readonly Color Red = new Color(1f, 0.19f, 0.19f, 1f);

        private TextMeshProUGUI _text;

        public static void Attach(Component view, TextMeshProUGUI text)
        {
            if (view == null || text == null) return;

            text.text = Plugin.GetLocalized("saber_sharing_warning");
            text.color = Red;
            text.fontStyle = FontStyles.Bold;
            text.alignment = TextAlignmentOptions.Center;
            text.enableWordWrapping = true;
            text.richText = true;

            var warning = view.gameObject.GetComponent<SaberSharingWarning>() ?? view.gameObject.AddComponent<SaberSharingWarning>();
            warning._text = text;
            warning.Refresh();
        }

        private void OnEnable()
        {
            SaberSharing.Changed += Refresh;
            Refresh();
        }

        private void OnDisable()
        {
            SaberSharing.Changed -= Refresh;
        }

        private void Refresh()
        {
            if (_text != null) _text.gameObject.SetActive(SaberSharing.Enabled);
        }
    }

    // "Share Custom Sabers": a copy of the Pro Mode toggle, icon and all, placed right after it in the modifiers panel while
    // TournamentAssistant holds the panel. The copy loses its GameplayModifierToggle so the game doesn't turn it back into
    // Pro Mode when it starts, and so nothing mistakes it for one of the game's modifiers
    // CustomSabersLite has its saber list right next to the modifiers, so a saber can be picked while a room is open.
    // This notices the new pick within a few seconds and starts its upload
    internal class SaberSelectionWatcher : MonoBehaviour
    {
        private const float CheckInterval = 3f;

        public PluginClient Client;
        private string _selection;
        private float _nextCheck;

        private void Update()
        {
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + CheckInterval;
            if (!SaberSharing.Enabled) return;

            var selection = SaberSharing.SelectionKey();
            if (selection == null || selection == _selection) return;
            _selection = selection;
            SaberSharing.Prepare(Client);
        }
    }

    internal static class ShareSabersModifier
    {
        private static GameObject _clone;
        private static Toggle _toggle;
        private static PluginClient _client;
        private static SaberSelectionWatcher _watcher;

        // While shown, the selected saber starts uploading as soon as sharing is on or another saber is picked, rather than when the next song loads
        public static void Add(GameplayModifiersPanelController controller, PluginClient client)
        {
            _client = client;
            SaberSharing.Prepare(client);

            if (_watcher == null) _watcher = new GameObject("TASaberSelectionWatcher").AddComponent<SaberSelectionWatcher>();
            _watcher.Client = client;

            try
            {
                if (_clone != null)
                {
                    Sync();
                    return;
                }

                var toggles = controller?.GetField<GameplayModifierToggle[]>("_gameplayModifierToggles");
                var proMode = toggles?.FirstOrDefault(x => x != null && x.name == "ProMode");
                if (proMode == null)
                {
                    Logger.Warning("Could not find the Pro Mode toggle to copy for Share Custom Sabers");
                    return;
                }

                var clone = Object.Instantiate(proMode.gameObject, proMode.transform.parent, false);
                clone.name = "TAShareCustomSabers";
                clone.transform.SetSiblingIndex(proMode.transform.GetSiblingIndex() + 1);

                var copied = clone.GetComponent<GameplayModifierToggle>();
                var toggle = Field<Toggle>(copied, "_toggle") ?? clone.GetComponentInChildren<Toggle>(true);
                var nameText = Field<TextMeshProUGUI>(copied, "_nameText") ?? clone.GetComponentsInChildren<TextMeshProUGUI>(true).FirstOrDefault();
                var multiplierText = Field<TextMeshProUGUI>(copied, "_multiplierText");
                if (copied != null) Object.DestroyImmediate(copied);

                // Anything that would localize the copy back to Pro Mode goes too
                foreach (var component in clone.GetComponentsInChildren<MonoBehaviour>(true).Where(x => x != null && x.GetType().Name.StartsWith("Localized")))
                {
                    Object.DestroyImmediate(component);
                }

                if (toggle == null)
                {
                    Object.Destroy(clone);
                    Logger.Warning("The Pro Mode toggle copy has no Toggle, Share Custom Sabers is not shown");
                    return;
                }

                if (nameText != null) nameText.text = Plugin.GetLocalized("share_custom_sabers");
                if (multiplierText != null) multiplierText.gameObject.SetActive(false);
                foreach (var hint in clone.GetComponentsInChildren<HoverHint>(true))
                {
                    hint.text = Plugin.GetLocalized("share_custom_sabers_hint");
                }

                toggle.SetIsOnWithoutNotify(SaberSharing.Enabled);
                toggle.onValueChanged.AddListener(on =>
                {
                    SaberSharing.Enabled = on;
                    if (on) SaberSharing.Prepare(_client);
                });
                toggle.interactable = true;

                var canvasGroup = clone.GetComponent<CanvasGroup>();
                if (canvasGroup != null)
                {
                    canvasGroup.alpha = 1f;
                    canvasGroup.interactable = true;
                    canvasGroup.blocksRaycasts = true;
                }
                clone.SetActive(true);

                _clone = clone;
                _toggle = toggle;
                SaberSharing.Changed += Sync;
                Logger.Info($"Added the Share Custom Sabers modifier, on: {SaberSharing.Enabled}");
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to add the Share Custom Sabers modifier: {e.Message}");
            }
        }

        // Handing the panel back to the game takes the copy away
        public static void Remove()
        {
            SaberSharing.Changed -= Sync;
            if (_clone != null) Object.Destroy(_clone);
            if (_watcher != null) Object.Destroy(_watcher.gameObject);
            _clone = null;
            _toggle = null;
            _client = null;
            _watcher = null;
        }

        private static void Sync()
        {
            if (_toggle == null) return;
            // Without notifying, so this doesn't write the setting back
            _toggle.SetIsOnWithoutNotify(SaberSharing.Enabled);
        }

        private static T Field<T>(object target, string name) where T : class
        {
            if (target == null) return null;
            try
            {
                return target.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(target) as T;
            }
            catch
            {
                return null;
            }
        }
    }
}
