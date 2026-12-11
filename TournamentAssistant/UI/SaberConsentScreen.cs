using BeatSaberMarkupLanguage;
using BeatSaberMarkupLanguage.FloatingScreen;
using HMUI;
using System;
using TournamentAssistant.UI.ViewControllers;
using TournamentAssistant.Utilities;
using UnityEngine;
using Logger = TournamentAssistantShared.Logger;
using Object = UnityEngine.Object;

namespace TournamentAssistant.UI
{
    // Asks once whether to share custom sabers, in front of the main menu. It comes back every time the menu does until it is answered,
    // and TournamentAssistant's menu won't open before then
    internal static class SaberConsentScreen
    {
        private static FloatingScreen _screen;

        public static void Show()
        {
            try
            {
                if (!SaberSharing.ConsentNeeded)
                {
                    Close();
                    return;
                }

                if (_screen != null)
                {
                    _screen.gameObject.SetActive(true);
                    return;
                }

                Logger.Info("Asking whether to share custom sabers");

                // In front of the main menu, a little lower than eye height so the menu's title stays visible
                var screen = FloatingScreen.CreateFloatingScreen(new Vector2(120f, 64f), false, new Vector3(0f, 1.45f, 2.55f), Quaternion.Euler(8f, 0f, 0f));
                Object.DontDestroyOnLoad(screen.gameObject);

                var view = BeatSaberUI.CreateViewController<SaberConsent>();
                view.Answered += share =>
                {
                    SaberSharing.AnswerConsent(share);
                    Close();
                };
                screen.SetRootViewController(view, ViewController.AnimationType.None);
                _screen = screen;
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to show the custom saber question: {e.Message}");
            }
        }

        // While a song plays the question waits, it comes back with the menu
        public static void Hide()
        {
            if (_screen != null) _screen.gameObject.SetActive(false);
        }

        public static void Close()
        {
            if (_screen != null) Object.Destroy(_screen.gameObject);
            _screen = null;
        }
    }
}
