using System;

namespace StageTourEnhanced
{
    internal static class Ownership
    {
        public const uint AppId = 4452700;
        public enum State { Unknown, Owned, NotOwned }

        public static State Current { get; private set; } = State.Unknown;

        public static void Poll()
        {
            if (Current != State.Unknown) return;
            try
            {
                var api = SteamApi.Find();
                if (api == null)
                {
                    // Without Steam there's no telling, so no custom songs.
                    Current = State.NotOwned;
                    Plugin.L.LogError("The game's Steam library wasn't found, so ownership can't be checked. Custom songs are disabled.");
                    return;
                }
                if (!api.IsValid) return;
                bool owned = api.AppId == AppId && api.IsSubscribed;
                Current = owned ? State.Owned : State.NotOwned;
                if (owned) Plugin.L.LogInfo("Steam ownership verified.");
                else Plugin.L.LogError("Stage Tour Enhanced needs a copy of Stage Tour owned on Steam. Custom songs are disabled.");
            }
            catch (MissingMemberException e)
            {
                // A Steam library we can't read never will be readable: no custom songs.
                Current = State.NotOwned;
                Plugin.L.LogError($"Ownership can't be checked with this version of the game's Steam library ({e.Message}). Custom songs are disabled.");
            }
            catch (Exception e) { Plugin.L.LogWarning($"Steam ownership check failed: {(e.InnerException ?? e).Message}"); }
        }

        public static bool Allowed
        {
            get { Poll(); return Current != State.NotOwned; }
        }
    }
}
