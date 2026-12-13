using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Menu.Settings;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using Object = UnityEngine.Object;

namespace StageTourEnhanced
{
    internal static class ModMenu
    {
        private const string PanelName = "STE_ModSettings";
        private static RebirthClient.Menu.SettingsMenu.SettingsMenu _menu;
        private static GameObject _panel;
        private static NavGroup _content;

        public static void Init(Harmony harmony)
        {
            var t = typeof(RebirthClient.Menu.SettingsMenu.SettingsMenu);
            var start = AccessTools.Method(t, "Start");
            if (start == null) { Plugin.L.LogWarning("ModMenu: SettingsMenu.Start not found"); return; }
            harmony.Patch(start, postfix: new HarmonyMethod(typeof(ModMenu), nameof(StartPostfix)));
            foreach (var n in new[] { "ShowGeneralSettings", "ShowAudioSettings", "ShowGraphicsSettings", "ShowAccountSettings", "ShowCredits" })
            {
                var m = AccessTools.Method(t, n);
                if (m != null) harmony.Patch(m, postfix: new HarmonyMethod(typeof(ModMenu), nameof(HidePostfix)));
            }
        }

        private static void HidePostfix()
        {
            try { if (_panel != null) _panel.SetActive(false); } catch { }
        }

        private static void StartPostfix(RebirthClient.Menu.SettingsMenu.SettingsMenu __instance)
        {
            try { Build(__instance); }
            catch (Exception e) { Plugin.L.LogWarning($"ModMenu: could not add the Mod tab: {e}"); }
        }

        private sealed class Templates
        {
            public GameObject Header, Toggle, Slider, Carousel, Button;
        }

        private static void Build(RebirthClient.Menu.SettingsMenu.SettingsMenu menu)
        {
            _menu = menu;
            var general = menu._generalSettingsTab;
            var credits = menu._creditsTab;
            if (general == null) { Plugin.L.LogWarning("ModMenu: general tab missing"); return; }
            if (general.transform.parent.Find(PanelName) != null) return;

            var srcContent = general.transform.Find("Viewport/Content");
            var tpl = new Templates
            {
                Header = srcContent?.Find("Gameplay Header")?.gameObject,
                Toggle = srcContent?.Find("No Fail")?.gameObject,
                Slider = srcContent?.Find("Audio Calibration")?.gameObject,
                Carousel = srcContent?.Find("Language")?.gameObject,
                Button = srcContent?.Find("CalibrateButton")?.gameObject,
            };
            if (tpl.Header == null || tpl.Toggle == null || tpl.Slider == null || tpl.Carousel == null || tpl.Button == null)
            {
                Plugin.L.LogWarning("ModMenu: settings layout changed, Mod tab not added.");
                return;
            }

            var holder = new GameObject("STE_Holder");
            holder.SetActive(false);
            Object.DontDestroyOnLoad(holder);
            var panel = Object.Instantiate(general, holder.transform);
            panel.name = PanelName;
            var content = panel.transform.Find("Viewport/Content");
            for (int i = content.childCount - 1; i >= 0; i--) Object.DestroyImmediate(content.GetChild(i).gameObject);
            SetText(panel.transform.Find("TitleSection/Title"), "Mod");
            SetText(panel.transform.Find("TitleSection/Subtitle"), $"Stage Tour Enhanced {Plugin.VERSION}");

            var b = new Builder(tpl, content);
            AddRows(b);

            panel.transform.SetParent(general.transform.parent, false);
            panel.SetActive(true);
            b.InitAll();
            panel.SetActive(false);
            Object.Destroy(holder);
            _panel = panel;
            _content = content.GetComponent<NavGroup>();

            AddSidebarButton(menu);
            Plugin.L.LogInfo("ModMenu: Mod tab added to Settings.");
        }

        private static void AddRows(Builder b)
        {
            b.Header("Custom Songs");
            b.Toggle("Show Custom Songs (restart to apply)", () => CustomSongs.Enabled.Value, v => { CustomSongs.Enabled.Value = v; Plugin.Cfg.Save(); });
            b.Toggle("Arcade Re-chart For Two Thumbs", () => CustomSongs.ArcadeRechart.Value,
                v => { CustomSongs.ArcadeRechart.Value = v; StageTourEnhanced.Charts.ArcadeRechart.Enabled = v; Plugin.Cfg.Save(); });
            b.Toggle("Arcade Mixes Instruments (Vocals, Drums, Keys...)", () => CustomSongs.ArcadeMix.Value,
                v => { CustomSongs.ArcadeMix.Value = v; StageTourEnhanced.Charts.ArcadeMix.Enabled = v; Plugin.Cfg.Save(); });
            foreach (StageTourEnhanced.Charts.ArcadeMix.Source s in Enum.GetValues(typeof(StageTourEnhanced.Charts.ArcadeMix.Source)))
            {
                int i = (int)s;
                b.Toggle("    Mix Uses " + s, () => CustomSongs.MixParts[i].Value,
                    v => { CustomSongs.MixParts[i].Value = v; StageTourEnhanced.Charts.ArcadeMix.Allowed[i] = v; Plugin.Cfg.Save(); });
            }

            b.Header("Audio");
            foreach (var bus in Audio.AudioOptions.Buses)
            {
                var opt = bus;
                b.Slider(opt.Label, () => opt.Volume.Value, v => { opt.Volume.Value = v; Plugin.Cfg.Save(); Audio.AudioOptions.MarkDirty(); });
            }
            b.Toggle("Mute Track On Miss", () => Audio.AudioOptions.MuteOnMiss.Value, v => { Audio.AudioOptions.MuteOnMiss.Value = v; Plugin.Cfg.Save(); });
            b.Toggle("Whammy Pitch Bend", () => Audio.AudioOptions.WhammyPitch.Value, v => { Audio.AudioOptions.WhammyPitch.Value = v; Plugin.Cfg.Save(); });

            b.Header("Display");
            b.Carousel("Window Mode", Display.Modes, () => Display.WindowMode.Value, v => { Display.WindowMode.Value = v; Plugin.Cfg.Save(); Display.Apply(); });
            b.Carousel("Window Size", Display.Sizes.Select(s => $"{s.w} x {s.h}").ToArray(), Display.SizeIndex, v =>
            {
                var s = Display.Sizes[Math.Clamp(v, 0, Display.Sizes.Length - 1)];
                Display.WindowSize.Value = $"{s.w}x{s.h}";
                Plugin.Cfg.Save();
                if (Display.WindowMode.Value == 2) Display.Apply();
            });
            b.Carousel("Frame Rate Limit", Display.FrameRates.Select(f => f >= 1000 ? "Unlimited" : f + " FPS").ToArray(), () =>
            {
                var s = Display.FrameRateSetting();
                int cur = s != null ? s.GetValue() : 60;
                int best = 0;
                for (int i = 0; i < Display.FrameRates.Length; i++) if (Math.Abs(Display.FrameRates[i] - cur) < Math.Abs(Display.FrameRates[best] - cur)) best = i;
                return best;
            }, v =>
            {
                var s = Display.FrameRateSetting();
                s?.SetValue(Display.FrameRates[Math.Clamp(v, 0, Display.FrameRates.Length - 1)]);
                if (Display.FrameRates[v] > 60) Display.VSyncSetting()?.SetValue(false);
            });
            b.Toggle("Pause When Game Loses Focus", () => Display.PauseOnFocusLoss.Value, v => { Display.PauseOnFocusLoss.Value = v; Plugin.Cfg.Save(); });

            AddCalibrationRows(b);

            b.Header("Tour");
            b.Slider("Tour Icon Size", () => TourHud.IconSize.Value, v => { TourHud.IconSize.Value = Math.Clamp(v, 25, 100); Plugin.Cfg.Save(); }, 25, 100, 5);
            b.Slider("Tour Icon Opacity", () => TourHud.IconOpacity.Value, v => { TourHud.IconOpacity.Value = v; Plugin.Cfg.Save(); });
            b.Slider("Tour Goals Size", () => TourHud.GoalsSize.Value, v => { TourHud.GoalsSize.Value = Math.Clamp(v, 25, 100); Plugin.Cfg.Save(); }, 25, 100, 5);
            b.Slider("Tour Goals Size (Co-op)", () => TourHud.GoalsSizeCoop.Value, v => { TourHud.GoalsSizeCoop.Value = Math.Clamp(v, 25, 100); Plugin.Cfg.Save(); }, 25, 100, 5);
            b.Slider("Tour Goals Opacity", () => TourHud.GoalsOpacity.Value, v => { TourHud.GoalsOpacity.Value = v; Plugin.Cfg.Save(); });
            b.Slider("Tour Goals Left / Right", () => TourHud.GoalsX.Value, v => { TourHud.GoalsX.Value = Math.Clamp(v, -50, 50); Plugin.Cfg.Save(); }, -50, 50, 2);
            b.Slider("Tour Goals Down / Up", () => TourHud.GoalsY.Value, v => { TourHud.GoalsY.Value = Math.Clamp(v, -50, 50); Plugin.Cfg.Save(); }, -50, 50, 2);
            b.Toggle("Co-op Tour", () => TourSync.Enabled.Value, v => { TourSync.Enabled.Value = v; Plugin.Cfg.Save(); });
            b.Toggle("Pause If A Controller Disconnects", () => DisconnectGuard.Enabled.Value, v => { DisconnectGuard.Enabled.Value = v; Plugin.Cfg.Save(); });

            b.Header("Guitar Controls");
            b.Toggle("Tilt Activates Stage Power", () => Keybinds.TiltEnabled.Value, Keybinds.SetTilt);
            b.Toggle("Keyboard Auto-Strum (No Strum Key)", () => NoStrum.Enabled.Value, v => { NoStrum.Enabled.Value = v; Plugin.Cfg.Save(); });
            foreach (var a in Keybinds.Guitar) b.Bind(a);
            b.Header("Drum Controls");
            foreach (var a in Keybinds.Drums) b.Bind(a);
            b.Header("Arcade Controls (5-Lane)");
            foreach (var a in Keybinds.Arcade5) b.Bind(a);
            b.Header("Arcade Controls (4-Lane)");
            foreach (var a in Keybinds.Arcade4) b.Bind(a);
            b.Header("Menu Controls");
            foreach (var a in Keybinds.Menu) b.Bind(a);
            b.Button("Reset All Controls To Default", () => { Keybinds.ResetAll(); b.RefreshBinds(); });
        }

        private static void AddCalibrationRows(Builder b)
        {
            Il2CppSystem.Collections.Generic.Dictionary<string, int> cal = null;
            try { cal = RebirthClient.Common.GlobalVariables.Players?.MainProfile?.InputCalibration; } catch { }
            if (cal == null || cal.Count == 0) return;
            var keys = new List<string>();
            foreach (var k in cal.Keys) keys.Add(k);
            b.Header("Controller Calibration");
            foreach (var key in keys)
            {
                var k = key;
                b.Slider(Keybinds.Words(k) + " Offset (ms)", () => { try { return cal[k]; } catch { return 0; } },
                    v => { try { cal[k] = v; } catch { } }, -300, 300, 5);
            }
            b.Button("Reset Controller Calibration To 0", () =>
            {
                foreach (var k in keys) { try { cal[k] = 0; } catch { } }
                Plugin.L.LogInfo("Controller calibration reset (reopen Settings to see the sliders update).");
            });
        }

        private static void AddSidebarButton(RebirthClient.Menu.SettingsMenu.SettingsMenu menu)
        {
            var sidebar = menu.transform.Find("SafeZone/Sidebar");
            var credits = sidebar?.Find("Credits");
            if (credits == null) { Plugin.L.LogWarning("ModMenu: sidebar not found"); return; }
            bool was = credits.gameObject.activeSelf;
            credits.gameObject.SetActive(false);
            GameObject btn;
            try { btn = Object.Instantiate(credits.gameObject, sidebar); }
            finally { credits.gameObject.SetActive(was); }
            btn.name = "STE_Mod";
            btn.transform.SetSiblingIndex(credits.GetSiblingIndex() + 1);
            SetText(btn.transform.Find("ButtonText"), "Mod");
            var nav = btn.GetComponent<ButtonNavigatable>();
            if (nav != null)
            {
                nav._onSubmit = new UnityEngine.UI.Button.ButtonClickedEvent();
                nav._onPlayerSubmit = new UnityEvent<RebirthClient.Common.Players.Player>();
                nav._onHoldSubmit = new UnityEvent<RebirthClient.Common.Players.Player>();
                nav._onSelected = new UnityEvent();
            }
            var comp = btn.GetComponent<ButtonComponent>();
            if (comp != null) Object.DestroyImmediate(comp);
            btn.SetActive(true);
            if (nav != null)
            {
                nav.AddOnSelectedListener(Act(ShowTab));
                nav.AddOnSubmitListener(Act(() => { ShowTab(); try { _content?.Focus(); } catch (Exception e) { Plugin.L.LogWarning("ModMenu focus: " + e.Message); } }));
            }
        }

        private static void ShowTab()
        {
            try
            {
                var m = _menu;
                if (m == null || _panel == null) return;
                foreach (var t in new[] { m._generalSettingsTab, m._audioSettingsTab, m._graphicsSettingsTab, m._accountSettingsTab, m._creditsTab })
                    if (t != null) t.SetActive(false);
                _panel.SetActive(true);
            }
            catch (Exception e) { Plugin.L.LogWarning("ModMenu: " + e.Message); }
        }

        private sealed class Builder
        {
            private readonly Templates _t;
            private readonly Transform _parent;
            private readonly List<Action> _inits = new();
            private readonly List<(Keybinds.ActionInfo a, TMP_Text label)> _binds = new();

            public Builder(Templates t, Transform parent) { _t = t; _parent = parent; }

            private GameObject Clone(GameObject template, string name)
            {
                var go = Object.Instantiate(template, _parent);
                go.name = "STE_" + name;
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    var tn = mb.GetIl2CppType().Name;
                    if (tn.Contains("SettingField") || tn.Contains("Locali")) Object.DestroyImmediate(mb);
                }
                return go;
            }

            public void InitAll()
            {
                foreach (var i in _inits)
                {
                    try { i(); } catch (Exception e) { Plugin.L.LogWarning("ModMenu row: " + e.Message); }
                }
            }

            public void Header(string text)
            {
                var go = Clone(_t.Header, "Header_" + text);
                var tmp = go.GetComponent<TMP_Text>();
                if (tmp != null) tmp.text = text;
            }

            public void Toggle(string text, Func<bool> get, Action<bool> set)
            {
                var go = Clone(_t.Toggle, text);
                var label = go.transform.Find("Text")?.GetComponent<TMP_Text>();
                if (label != null) label.text = text;
                var field = go.GetComponent<ToggleField>();
                // Copied rows keep the original's hidden links to game settings: drop them.
                if (field != null) field._onValueChanged = new UnityEvent<bool>();
                _inits.Add(() => field.Initialize(get(), Conv<UnityAction<bool>, bool>(set)));
            }

            public void Slider(string text, Func<int> get, Action<int> set, int min = 0, int max = 100, int step = 5)
            {
                var go = Clone(_t.Slider, text);
                var label = go.transform.Find("Text")?.GetComponent<TMP_Text>();
                if (label != null) label.text = text;
                var field = go.GetComponent<SliderField>();
                if (field != null) field._onValueChanged = new UnityEvent<double>();
                _inits.Add(() =>
                {
                    field.Initialize(get(), Conv<UnityAction<int>, int>(set),
                        new Il2CppSystem.Nullable<int>(min), new Il2CppSystem.Nullable<int>(max), new Il2CppSystem.Nullable<int>(step),
                        new Il2CppSystem.Nullable<int>(0), null);
                    field._min = min;
                    field._max = max;
                    field._stepSize = step;
                    field._jumpStepCount = 2;
                    field._decimalPlaces = 0;
                    if (field._slider != null) { field._slider.minValue = min; field._slider.maxValue = max; field._slider.wholeNumbers = false; }
                    field.SetValueWithoutNotify((double)get());
                });
            }

            public void Carousel(string text, string[] options, Func<int> get, Action<int> set)
            {
                var go = Clone(_t.Carousel, text);
                var label = go.transform.Find("Text")?.GetComponent<TMP_Text>();
                if (label != null) label.text = text;
                var field = go.GetComponent<CarouselField>();
                // The template is the game's Language picker: without this, changing one of our options
                // also changed the game's language.
                if (field != null) field._onValueChanged = new UnityEvent<int>();
                _inits.Add(() =>
                {
                    field._disableLocalization = true;
                    var list = new Il2CppSystem.Collections.Generic.List<string>();
                    foreach (var o in options) list.Add(o);
                    field.Initialize(Math.Clamp(get(), 0, options.Length - 1), list.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<string>>(), "");
                    field.AddListener(Conv<UnityAction<int>, int>(set));
                });
            }

            public TMP_Text Button(string text, Action onSubmit)
            {
                var go = Clone(_t.Button, text);
                var label = go.transform.Find("Text")?.GetComponent<TMP_Text>();
                if (label != null) label.text = text;
                var nav = go.GetComponent<ButtonNavigatable>();
                if (nav != null)
                {
                    nav._onSubmit = new UnityEngine.UI.Button.ButtonClickedEvent();
                    nav._onPlayerSubmit = new UnityEvent<RebirthClient.Common.Players.Player>();
                    nav._onHoldSubmit = new UnityEvent<RebirthClient.Common.Players.Player>();
                    nav._onSelected = new UnityEvent();
                    _inits.Add(() => nav.AddOnSubmitListener(Act(onSubmit)));
                }
                return label;
            }

            public void Bind(Keybinds.ActionInfo a)
            {
                TMP_Text label = null;
                label = Button(a.Label, () =>
                {
                    if (Keybinds.Capturing || label == null || UnityEngine.Time.unscaledTime < Keybinds.IgnoreRowClicksUntil) return;
                    label.text = Row(a.Label, a.Axis ? "Press a button or move the control... (Esc cancels)" : "Press a key or button... (Esc cancels)");
                    Keybinds.BeginCapture(a, _ => RefreshBinds()); // every row: a rebind can take a control off another action
                });
                if (label != null)
                {
                    label.richText = true;
                    _binds.Add((a, label));
                    _inits.Add(() => label.text = Row(a.Label, Keybinds.Ready ? Keybinds.Describe(a) : "Default"));
                }
            }

            public void RefreshBinds()
            {
                foreach (var (a, label) in _binds)
                {
                    try { if (label != null) label.text = Row(a.Label, Keybinds.Describe(a)); } catch { }
                }
            }

            private static string Row(string name, string value) => $"{name}<pos=45%><color=#9fb4d6>{value}</color>";
        }

        private static UnityAction Act(Action a) =>
            DelegateSupport.ConvertDelegate<UnityAction>(new Action(() => { try { a(); } catch (Exception e) { Plugin.L.LogWarning("ModMenu: " + e.Message); } }));

        private static TDel Conv<TDel, T>(Action<T> a) where TDel : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase =>
            DelegateSupport.ConvertDelegate<TDel>(new Action<T>(v => { try { a(v); } catch (Exception e) { Plugin.L.LogWarning("ModMenu: " + e.Message); } }));

        private static void SetText(Transform t, string text)
        {
            if (t == null) return;
            foreach (var mb in t.GetComponents<MonoBehaviour>())
                if (mb != null && mb.GetIl2CppType().Name.Contains("Locali")) Object.DestroyImmediate(mb);
            var tmp = t.GetComponent<TMP_Text>();
            if (tmp != null) tmp.text = text;
        }

        private static void DumpSettings(string file)
        {
            var sb = new StringBuilder();
            foreach (var st in Resources.FindObjectsOfTypeAll<RebirthClient.Common.Settings.Setting>())
            {
                string val = "?";
                try
                {
                    var b = st.TryCast<RebirthClient.Common.Settings.BooleanSetting>();
                    var f = st.TryCast<RebirthClient.Common.Settings.FloatSetting>();
                    var n = st.TryCast<RebirthClient.Common.Settings.IntSetting>();
                    var en = st.TryCast<RebirthClient.Common.Settings.EnumSetting>();
                    if (b != null) val = b.GetValue().ToString();
                    else if (f != null) val = $"{f.GetValue()} [{f.MinValue}..{f.MaxValue}]";
                    else if (en != null) val = $"{en.GetValue()} of [{string.Join(",", en._enumValues)}]";
                    else if (n != null) val = $"{n.GetValue()} [{n.MinValue}..{n.MaxValue}]";
                }
                catch (Exception e) { val = "err " + e.Message; }
                sb.AppendLine($"{st.GetIl2CppType().Name}\t{st.name}\t{st.Name}\t= {val}\t(default {st.DefaultValueAsString})");
            }
            File.WriteAllText(file, sb.ToString());
        }

        private static void Dump(GameObject root, string file)
        {
            var sb = new StringBuilder();
            Walk(root.transform, 0, sb);
            File.WriteAllText(file, sb.ToString());
        }

        private static void Walk(Transform t, int depth, StringBuilder sb)
        {
            sb.Append(' ', depth * 2).Append(t.gameObject.activeSelf ? "+ " : "- ").Append(t.name).Append("  [");
            var comps = t.GetComponents<Component>();
            sb.Append(string.Join(", ", comps.Where(c => c != null).Select(c => c.GetIl2CppType().Name)));
            sb.Append(']');
            var text = t.GetComponent<TMP_Text>();
            if (text != null) sb.Append("  \"").Append((text.text ?? "").Replace("\n", " ")).Append('"');
            sb.AppendLine();
            for (int i = 0; i < t.childCount; i++) Walk(t.GetChild(i), depth + 1, sb);
        }
    }
}
