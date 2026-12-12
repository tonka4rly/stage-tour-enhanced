using System;
using BepInEx.Configuration;
using HarmonyLib;

namespace StageTourEnhanced
{
    /// A small raised "CUSTOM" tag after a custom song's name in the song list, so custom songs stand out from the
    /// official setlist. Only the label on screen changes (TextMeshPro rich text); the song's title in the library,
    /// search and sorting stay as they are. Official Stage Tour songs get nothing.
    internal static class CustomSongTag
    {
        public static ConfigEntry<bool> Enabled;
        private const string Tag = " <size=55%><voffset=0.45em><color=#9BE3EACC><b>CUSTOM</b></color></voffset></size>";

        public static void Init(ConfigFile config, Harmony harmony)
        {
            Enabled = config.Bind("Songs", "CustomTag", true, "Show a small CUSTOM tag after custom songs' names in the song list.");
            var init = AccessTools.Method(typeof(RebirthClient.Menu.MusicLibrary.SongListItem), "Initialize");
            if (init == null) { Plugin.L.LogWarning("CustomSongTag: SongListItem.Initialize not found"); return; }
            harmony.Patch(init, postfix: new HarmonyMethod(typeof(CustomSongTag), nameof(InitializePostfix)));
        }

        private static void InitializePostfix(RebirthClient.Menu.MusicLibrary.SongListItem __instance)
        {
            try
            {
                if (!Enabled.Value) return;
                var text = __instance._songNameText;
                if (text == null || !CustomSongs.IsCustom(__instance._entry?.Id)) return;
                var current = text.text ?? "";
                if (current.EndsWith(Tag, StringComparison.Ordinal)) return; // row reused for the same song
                text.richText = true;
                text.text = current + Tag;
            }
            catch (Exception e) { Trace.Write("custom tag: " + e.Message); }
        }
    }
}
