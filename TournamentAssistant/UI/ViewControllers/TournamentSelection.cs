#pragma warning disable CS0649
#pragma warning disable IDE0060
#pragma warning disable IDE0051
using BeatSaberMarkupLanguage.Attributes;
using BeatSaberMarkupLanguage.Components;
using BeatSaberMarkupLanguage.ViewControllers;
using HMUI;
using System;
using System.Collections.Generic;
using System.Linq;
using TournamentAssistant.UI.CustomListItems;
using TournamentAssistantShared.Models;

namespace TournamentAssistant.UI.ViewControllers
{
    [HotReload(RelativePathToLayout = @"TournamentSelection.bsml")]
    internal class TournamentSelection : BSMLAutomaticViewController
    {
        // For this method of setting the ResourceName, this class must be the first class in the file.

        public event Action<Tournament> TournamentSelected;

        [UIComponent("tournament-list")]
        public CustomCellListTableData tournamentList;

        [UIValue("tournaments")]
        public List<object> tournaments = new();

        protected override void DidActivate(bool firstActivation, bool addedToHierarchy, bool screenSystemEnabling)
        {
            base.DidActivate(firstActivation, addedToHierarchy, screenSystemEnabling);
#if BS_1_39_1_OR_NEWER
            tournamentList.TableView.ClearSelection();
#else
            tournamentList.tableView.ClearSelection();
#endif
        }

        public void SetTournaments(List<Tournament> tournaments)
        {
            if (tournaments != null)
            {
                this.tournaments.Clear();
                this.tournaments.AddRange(tournaments.Select(x => new TournamentListItem(x)));
#if BS_1_39_1_OR_NEWER
                tournamentList?.TableView.ReloadData();
#else
                tournamentList?.tableView.ReloadData();
#endif
            }
        }

        [UIAction("tournament-selected")]
        private void TournamentClicked(TableView sender, TournamentListItem tournamentListItem)
        {
            TournamentSelected?.Invoke(tournamentListItem.tournament);
        }

        [UIAction("#post-parse")]
        private void PostParse()
        {
#if BS_1_39_1_OR_NEWER
            tournamentList?.TableView.ReloadData();
#else
            tournamentList?.tableView.ReloadData();
#endif
        }
    }
}
