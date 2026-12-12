using System;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace StageTourEnhanced
{
    internal static class TourHud
    {
        public static ConfigEntry<int> IconSize;
        public static ConfigEntry<int> IconOpacity;
        public static ConfigEntry<int> GoalsSize, GoalsSizeCoop, GoalsOpacity, GoalsX, GoalsY;

        // The Tour goals panel(s) of the song being played, and where each started.
        private static readonly System.Collections.Generic.List<(RectTransform rt, Vector2 home)> _goals = new();
        private static bool _coop;
        private static float _next;

        public static void Init(ConfigFile config, Harmony harmony)
        {
            IconSize = config.Bind("Tour", "IconSize", 100, new ConfigDescription("Size of the Tour perk/item icons on the gameplay screen (%).", new AcceptableValueRange<int>(25, 100)));
            IconOpacity = config.Bind("Tour", "IconOpacity", 100, new ConfigDescription("Opacity of the Tour perk/item icons (%).", new AcceptableValueRange<int>(0, 100)));
            GoalsSize = config.Bind("Tour", "GoalsSize", 100, new ConfigDescription("Size of the Tour goals panel during a song (%).", new AcceptableValueRange<int>(25, 100)));
            GoalsSizeCoop = config.Bind("Tour", "GoalsSizeCoop", 70, new ConfigDescription("Size of the Tour goals panel when more than one highway is on screen (%): smaller so it doesn't cover the next highway.", new AcceptableValueRange<int>(25, 100)));
            GoalsOpacity = config.Bind("Tour", "GoalsOpacity", 100, new ConfigDescription("Opacity of the Tour goals panel (%).", new AcceptableValueRange<int>(0, 100)));
            GoalsX = config.Bind("Tour", "GoalsOffsetX", 0, new ConfigDescription("Moves the Tour goals panel left (-) or right (+), in % of the screen width.", new AcceptableValueRange<int>(-50, 50)));
            GoalsY = config.Bind("Tour", "GoalsOffsetY", 0, new ConfigDescription("Moves the Tour goals panel down (-) or up (+), in % of the screen height.", new AcceptableValueRange<int>(-50, 50)));
            var g = AccessTools.Method(typeof(RebirthClient.Gameplay.HUD.Campaign.CrowdDesireProgressContainer), "GameplayStart");
            if (g != null) harmony.Patch(g, postfix: new HarmonyMethod(typeof(TourHud), nameof(GoalsPostfix)));
            var m = AccessTools.Method(typeof(RebirthClient.Gameplay.HUD.Campaign.ItemActorContainer), "GameplayStart");
            if (m != null) harmony.Patch(m, postfix: new HarmonyMethod(typeof(TourHud), nameof(Postfix)));
        }

        private static void GoalsPostfix(RebirthClient.Gameplay.HUD.Campaign.CrowdDesireProgressContainer __instance)
        {
            try
            {
                _goals.RemoveAll(x => x.rt == null || x.rt.WasCollected);
                var rt = __instance.GetComponent<RectTransform>();
                if (rt == null) return;
                if (!_goals.Exists(x => x.rt.Pointer == rt.Pointer)) _goals.Add((rt, rt.anchoredPosition));
                _coop = UnityEngine.Object.FindObjectsOfType<RebirthClient.Gameplay.Controllers.HighwayController>().Length > 1;
                ApplyGoals();
            }
            catch (Exception e) { Plugin.L.LogWarning("TourHud goals: " + e.Message); }
        }

        /// Size, opacity and position from the settings; runs again while a song plays so menu changes show at once.
        public static void Tick()
        {
            if (_goals.Count == 0 || Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            ApplyGoals();
        }

        private static void ApplyGoals()
        {
            try
            {
                _goals.RemoveAll(x => x.rt == null || x.rt.WasCollected);
                foreach (var (rt, home) in _goals)
                {
                    float s = Mathf.Clamp(_coop ? GoalsSizeCoop.Value : GoalsSize.Value, 25, 100) / 100f;
                    rt.localScale = new Vector3(s, s, 1f);
                    var canvas = rt.GetComponentInParent<Canvas>()?.rootCanvas;
                    var size = canvas != null ? ((RectTransform)canvas.transform).rect.size : new Vector2(1920, 1080);
                    rt.anchoredPosition = home + new Vector2(size.x * GoalsX.Value / 100f, size.y * GoalsY.Value / 100f);
                    var go = rt.gameObject;
                    var cg = go.GetComponent<CanvasGroup>() ?? go.AddComponent<CanvasGroup>();
                    cg.alpha = Mathf.Clamp(GoalsOpacity.Value, 0, 100) / 100f;
                }
            }
            catch (Exception e) { Plugin.L.LogWarning("TourHud goals: " + e.Message); _goals.Clear(); }
        }

        private static void Postfix(RebirthClient.Gameplay.HUD.Campaign.ItemActorContainer __instance)
        {
            try
            {
                var t = __instance._actorContainer ?? __instance.transform;
                float s = Mathf.Clamp(IconSize.Value, 25, 100) / 100f;
                t.localScale = new Vector3(s, s, 1f);
                var go = t.gameObject;
                var cg = go.GetComponent<CanvasGroup>() ?? go.AddComponent<CanvasGroup>();
                cg.alpha = Mathf.Clamp(IconOpacity.Value, 0, 100) / 100f;
            }
            catch (Exception e) { Plugin.L.LogWarning("TourHud: " + e.Message); }
        }
    }
}
