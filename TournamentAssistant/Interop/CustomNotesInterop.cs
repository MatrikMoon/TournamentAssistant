namespace TournamentAssistant.Interop
{
    static class CustomNotesInterop
    {
        // Disabled from 1.34.2 until CustomNotes updates for it
        public static void EnableHMDOnly()
        {
#if !BS_1_34_2_OR_NEWER
            CustomNotes.Utilities.LayerUtils.EnableHMDOnly();
#endif
        }

        public static void DisableHMDOnly()
        {
#if !BS_1_34_2_OR_NEWER
            CustomNotes.Utilities.LayerUtils.DisableHMDOnly();
#endif
        }
    }
}
