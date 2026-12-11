#pragma warning disable 0649
#pragma warning disable 0414
using BeatSaberMarkupLanguage.Attributes;
using System;
using TMPro;
using TournamentAssistant.Utilities;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using UnityEngine;
using UnityEngine.UI;
using Logger = TournamentAssistantShared.Logger;

namespace TournamentAssistant.UI.CustomListItems
{
    public class TournamentListItem
    {
        public Tournament tournament;
        private bool loadingImage;

        [UIValue("tournament-name")]
        private string tournamentName;

        [UIValue("tournament-details")]
        private string tournamentDetails;

        [UIComponent("tournament-image")]
        private RawImage tournamentImage;
        private Texture2D tournamentImageTexture;

        [UIComponent("tournament-name-text")]
        private TextMeshProUGUI tournamentNameText;

        [UIComponent("tournament-details-text")]
        private TextMeshProUGUI serverDetailsText;

        [UIComponent("bg")]
        private Image background;

        public TournamentListItem(Tournament tournament)
        {
            this.tournament = tournament;
            tournamentName = tournament.Settings.TournamentName;
            tournamentDetails = tournament.Server.Name ?? $"{tournament.Server.Address}:{tournament.Server.WebsocketPort}";
        }

        [UIAction("#post-parse")]
        private void ConfigureTextSizing()
        {
            EnableTextSizing(tournamentNameText);
            EnableTextSizing(serverDetailsText);
        }

        private static void EnableTextSizing(TextMeshProUGUI text)
        {
            // Older BSML versions do not expose these TextMesh Pro settings in markup.
            text.fontSizeMin = 1.25f;
            text.fontSizeMax = text.fontSize;
            text.enableAutoSizing = true;
        }

        [UIAction("refresh-visuals")]
        public void Refresh(bool selected, bool highlighted)
        {
            LoadTournamentImage();

            RoundedListHighlight.Apply(background, selected, highlighted, 10f, 1.5f);
            serverDetailsText.color = new Color(0.65f, 0.65f, 0.65f, 1f);
        }

        private async void LoadTournamentImage()
        {
            var imageKey = tournament.Settings.TournamentImage;
            if (tournamentImage == null || string.IsNullOrWhiteSpace(imageKey) || tournamentImage.texture != Texture2D.blackTexture)
            {
                return;
            }

            if (tournamentImageTexture != null)
            {
                tournamentImage.texture = tournamentImageTexture;
                return;
            }

            if (loadingImage) return;

            loadingImage = true;
            try
            {
                var url = $"https://{Constants.MASTER_SERVER}:{Constants.MASTER_API_PORT}/api/file/{imageKey}";
                tournamentImageTexture = await ImageDownloadManager.DownloadTexture(url, imageKey);

                // The list can be closed while a thumbnail is downloading.
                if (tournamentImage != null)
                {
                    tournamentImage.texture = tournamentImageTexture != null ? tournamentImageTexture : Texture2D.whiteTexture;
                    tournamentImage.color = tournamentImageTexture != null ? Color.white : Color.clear;
                }
            }
            catch (Exception e)
            {
                Logger.Error(e.ToString());
            }
            finally
            {
                loadingImage = false;
            }
        }
    }
}
