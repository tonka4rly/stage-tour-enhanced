using System;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;

namespace StageTourEnhanced
{
    [BepInPlugin(GUID, NAME, VERSION)]
    public class Plugin : BasePlugin
    {
        public const string GUID = "com.reuben.stagetourenhanced";
        public const string NAME = "Stage Tour Enhanced";
        public const string VERSION = "0.7.1";

        internal static ManualLogSource L;
        internal static string DataDir;
        internal static BepInEx.Configuration.ConfigFile Cfg;

        public override void Load()
        {
            L = Log;
            Cfg = Config;
            DataDir = Path.Combine(Paths.BepInExRootPath, "StageTourEnhanced");
            Directory.CreateDirectory(DataDir);

            Trace.Init();
            System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(Plugin).Assembly, Audio.OggOpus.Resolver);
            var harmony = new Harmony(GUID);
            GameScene.Init(harmony);
            SentryBlock.Apply(harmony);
            SentryBlock.CloseIfRunning();
            ApiGuard.Apply(harmony);
            CustomSongs.Init(Config, harmony);
            CustomSongTag.Init(Config, harmony);
            Keybinds.Init(Config, harmony);
            NoStrum.Init(Config, harmony);
            ModMenu.Init(harmony);
            CoopNet.Init(harmony);
            Audio.AudioOptions.Init(Config, harmony);
            Display.Init(Config, harmony);
            DisconnectGuard.Init(Config, harmony);
            TourHud.Init(Config, harmony);
            TourSync.Init(Config);
            Battle.Init(Config, harmony);
            InstrumentFilter.Init(harmony);
            PartyTour.Init(harmony);
            LocalCoopTour.Init(harmony); CoopDesires.Init(harmony); BandSetup.Init(harmony); OnlineTour.Init(harmony); MemberTourUi.Init(harmony);
            TourVote.Init(harmony); TourSongFilter.Init(harmony);

            ClassInjector.RegisterTypeInIl2Cpp<Watcher>();
            AddComponent<Watcher>();

            L.LogInfo($"{NAME} {VERSION} loaded. Output folder: {DataDir}");
        }
    }
}
