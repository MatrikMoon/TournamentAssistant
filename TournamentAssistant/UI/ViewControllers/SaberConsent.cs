#pragma warning disable IDE0044
#pragma warning disable CS0649
#pragma warning disable CS0414
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.ViewControllers;
using System;
using TMPro;

namespace TournamentAssistant.UI.ViewControllers
{
    // The question about sharing custom sabers. There's no way to close it but to answer
    [HotReload(RelativePathToLayout = @"SaberConsent.bsml")]
    internal class SaberConsent : BSMLAutomaticViewController
    {
        public event Action<bool> Answered;

        [UIValue("title-text")]
        private string titleText = Plugin.GetLocalized("saber_sharing_title");

        [UIValue("question-text")]
        private string questionText = Plugin.GetLocalized("saber_sharing_question");

        [UIValue("details-text")]
        private string detailsText = Plugin.GetLocalized("saber_sharing_details");

        [UIValue("yes-text")]
        private string yesText = Plugin.GetLocalized("saber_sharing_yes");

        [UIValue("no-text")]
        private string noText = Plugin.GetLocalized("saber_sharing_no");

        [UIComponent("title-text")]
        private TextMeshProUGUI title;

        [UIAction("#post-parse")]
        private void PostParse()
        {
            if (title != null) title.color = SaberSharingWarning.Red;
        }

        [UIAction("yes-pressed")]
        private void YesPressed() => Answered?.Invoke(true);

        [UIAction("no-pressed")]
        private void NoPressed() => Answered?.Invoke(false);
    }
}
