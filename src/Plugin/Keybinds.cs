using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using BepInEx.Configuration;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

namespace StageTourEnhanced
{
    internal static class Keybinds
    {
        public sealed class Binding
        {
            public string Map, Action, Path, Groups;
            public int Index;
            public string Id => $"{Map}/{Action} #{Index}";
            public string Prefix => Path.StartsWith("<") && Path.IndexOf('>') > 0 ? Path.Substring(0, Path.IndexOf('>') + 1) : "";
            public string Current => _overrides.TryGetValue(Id, out var p) && !string.IsNullOrWhiteSpace(p) ? p : Path;
        }

        public sealed class ActionInfo
        {
            public string Map, Action, Label;
            public bool Axis;
        }

        public static readonly ActionInfo[] Guitar =
        {
            new() { Map = "FiveFretGuitar", Action = "Green", Label = "Green Fret" },
            new() { Map = "FiveFretGuitar", Action = "Red", Label = "Red Fret" },
            new() { Map = "FiveFretGuitar", Action = "Yellow", Label = "Yellow Fret" },
            new() { Map = "FiveFretGuitar", Action = "Blue", Label = "Blue Fret" },
            new() { Map = "FiveFretGuitar", Action = "Orange", Label = "Orange Fret" },
            new() { Map = "FiveFretGuitar", Action = "StrumUp", Label = "Strum Up" },
            new() { Map = "FiveFretGuitar", Action = "StrumDown", Label = "Strum Down" },
            new() { Map = "FiveFretGuitar", Action = "Power", Label = "Stage Power" },
            new() { Map = "FiveFretGuitar", Action = "Whammy", Label = "Whammy", Axis = true },
            new() { Map = "FiveFretGuitar", Action = "Tilt", Label = "Tilt", Axis = true },
        };

        public static readonly ActionInfo[] Drums =
        {
            new() { Map = "FourLaneDrums", Action = "Kick", Label = "Kick" },
            new() { Map = "FourLaneDrums", Action = "RedPad", Label = "Red Pad" },
            new() { Map = "FourLaneDrums", Action = "YellowPad", Label = "Yellow Pad" },
            new() { Map = "FourLaneDrums", Action = "BluePad", Label = "Blue Pad" },
            new() { Map = "FourLaneDrums", Action = "GreenPad", Label = "Green Pad" },
            new() { Map = "FourLaneDrums", Action = "YellowCymbal", Label = "Yellow Cymbal" },
            new() { Map = "FourLaneDrums", Action = "BlueCymbal", Label = "Blue Cymbal" },
            new() { Map = "FourLaneDrums", Action = "GreenCymbal", Label = "Green Cymbal" },
        };

        // "Arcade" mode: the 4-lane and 5-lane track instruments played on a keyboard or controller.
        public static readonly ActionInfo[] Arcade5 =
        {
            new() { Map = "FiveLaneGamepad", Action = "Lane1", Label = "Lane 1" },
            new() { Map = "FiveLaneGamepad", Action = "Lane2", Label = "Lane 2" },
            new() { Map = "FiveLaneGamepad", Action = "Lane3", Label = "Lane 3" },
            new() { Map = "FiveLaneGamepad", Action = "Lane3Alt", Label = "Lane 3 (second key)" },
            new() { Map = "FiveLaneGamepad", Action = "Lane4", Label = "Lane 4" },
            new() { Map = "FiveLaneGamepad", Action = "Lane5", Label = "Lane 5" },
            new() { Map = "FiveLaneGamepad", Action = "Power", Label = "Stage Power" },
        };

        public static readonly ActionInfo[] Arcade4 =
        {
            new() { Map = "FourLaneGamepad", Action = "Lane1", Label = "Lane 1" },
            new() { Map = "FourLaneGamepad", Action = "Lane2", Label = "Lane 2" },
            new() { Map = "FourLaneGamepad", Action = "Lane3", Label = "Lane 3" },
            new() { Map = "FourLaneGamepad", Action = "Lane4", Label = "Lane 4" },
            new() { Map = "FourLaneGamepad", Action = "Power", Label = "Stage Power" },
        };

        public static readonly ActionInfo[] Menu =
        {
            new() { Map = "Menu", Action = "Green", Label = "Confirm" },
            new() { Map = "Menu", Action = "Red", Label = "Back" },
            new() { Map = "Menu", Action = "Up", Label = "Up" },
            new() { Map = "Menu", Action = "Down", Label = "Down" },
            new() { Map = "Menu", Action = "Left", Label = "Left" },
            new() { Map = "Menu", Action = "Right", Label = "Right" },
            new() { Map = "Menu", Action = "Start", Label = "Pause / Options" },
            new() { Map = "Vocals", Action = "Power", Label = "Vocals Stage Power" },
        };

        public static ConfigEntry<bool> TiltEnabled;

        private static string _file;
        private static List<Binding> _defaults;
        private static Dictionary<string, string> _overrides = new(StringComparer.OrdinalIgnoreCase);
        private static DateTime _loadedAt;
        private static readonly List<InputActionAsset> _live = new();

        private static ActionInfo _capture;
        private static Action<string> _captureDone;
        private static bool _armed;
        private static float _captureStart;
        private static List<(InputControl c, ButtonControl b, float baseline)> _controls;

        public static bool Capturing => _capture != null;
        /// A rebind done with a mouse click: the same click's release would press the row again
        /// and start a new rebind, so the menu ignores clicks on rows until this time.
        public static float IgnoreRowClicksUntil;
        public static bool Ready => _defaults != null;

        public static void Init(ConfigFile config, Harmony harmony)
        {
            TiltEnabled = config.Bind("Controls", "TiltActivatesStagePower", true, "Tilting the guitar activates Stage Power.");
            _file = System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "StageTourEnhanced.keybinds.txt");
            var create = AccessTools.Method(typeof(RebirthClient.Common.Input.InputManager), "CreatePlayerActions");
            if (create == null) { Plugin.L.LogWarning("Keybinds: CreatePlayerActions not found"); return; }
            harmony.Patch(create, postfix: new HarmonyMethod(typeof(Keybinds), nameof(CreatePostfix)));
            var keyRefresh = AccessTools.Method(typeof(KeyControl), "RefreshConfiguration");
            if (keyRefresh != null) harmony.Patch(keyRefresh, postfix: new HarmonyMethod(typeof(Keybinds), nameof(KeyRefreshPostfix)));
            var refresh = AccessTools.Method(typeof(RebirthClient.Common.Input.Glyphs.Sources.KeyboardGlyphSource), "RefreshGlyphs");
            if (refresh != null) harmony.Patch(refresh, postfix: new HarmonyMethod(typeof(Keybinds), nameof(GlyphsPostfix)));
        }

        // Mouse buttons: actions only ever listen to the player's one device (the keyboard), so a mouse
        // button is bound as a spare key (F20-F24) and pressing the button presses that key, with the
        // mouse event's own timestamp (moved up to the last keyboard event's time if that is later).
        private static readonly string[] MouseButtons = { "leftButton", "rightButton", "middleButton", "forwardButton", "backButton" };
        private const int FirstSpareKey = 119; // UnityEngine.InputSystem.Key.F20
        private static bool _hooked;
        private static int _mouseDown; // bits for MouseButtons
        private static Il2CppSystem.Action<UnityEngine.InputSystem.LowLevel.InputEventPtr, InputDevice> _onEvent;

        /// The path an action really gets for a stored binding: mouse buttons become their spare keys.
        private static string Resolve(string path)
        {
            if (path == null || !path.StartsWith("<Mouse>/", StringComparison.OrdinalIgnoreCase)) return path;
            int i = Array.FindIndex(MouseButtons, m => m.Equals(path.Substring(8), StringComparison.OrdinalIgnoreCase));
            return i < 0 ? "none" : "<Keyboard>/f" + (20 + i);
        }

        private static void HookMouse()
        {
            if (_hooked || !_overrides.Values.Any(p => p.StartsWith("<Mouse>", StringComparison.OrdinalIgnoreCase))) return;
            try
            {
                _onEvent = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<UnityEngine.InputSystem.LowLevel.InputEventPtr, InputDevice>>(
                    new Action<UnityEngine.InputSystem.LowLevel.InputEventPtr, InputDevice>(OnInputEvent));
                var unused = InputSystem.onEvent + _onEvent;
                _hooked = true;
                RenameSpareKeys();
                RefreshGlyphSources();
                Plugin.L.LogInfo("Keybinds: mouse buttons are live.");
            }
            catch (Exception e) { Plugin.L.LogWarning("Keybinds: mouse buttons unavailable: " + e.Message); }
        }

        private static unsafe void OnInputEvent(UnityEngine.InputSystem.LowLevel.InputEventPtr ev, InputDevice device)
        {
            try
            {
                var mouse = Mouse.current;
                var kb = Keyboard.current;
                if (mouse == null || kb == null || device == null) return;
                if (device.Pointer == kb.Pointer) { OnKeyboardEvent(ev); return; }
                if (device.Pointer != mouse.Pointer) return;
                int down = 0;
                for (int i = 0; i < MouseButtons.Length; i++)
                {
                    var b = mouse.TryGetChildControl(MouseButtons[i])?.TryCast<ButtonControl>();
                    if (b == null) continue;
                    float v;
                    if (!b.ReadValueFromEvent(ev, out v)) { if ((_mouseDown & (1 << i)) != 0) down |= 1 << i; continue; }
                    if (v >= 0.5f) down |= 1 << i;
                }
                if (down == _mouseDown) return;
                _mouseDown = down;
                var raw = (byte*)ev.data;
                double internalTime = *(double*)(raw + 8); // event time sits at byte 8 (NativeInputEvent: type, size, device, time, id)
                if (internalTime < _lastKeyboardTime) internalTime = _lastKeyboardTime; // never before a key already seen
                // Send the spare-key bytes (F20..F24 sit in bytes 14 and 15 of the keyboard's key bits).
                byte* e = stackalloc byte[32];
                for (int byteIndex = 14; byteIndex <= 15; byteIndex++)
                {
                    byte value = 0;
                    for (int i = 0; i < MouseButtons.Length; i++)
                    {
                        int key = FirstSpareKey + i;
                        if (key / 8 == byteIndex && (down & (1 << i)) != 0) value |= (byte)(1 << (key % 8));
                    }
                    for (int k = 0; k < 32; k++) e[k] = 0;
                    *(int*)e = 0x444C5441;                 // 'DLTA' delta state event
                    *(ushort*)(e + 4) = 29;                // size
                    *(ushort*)(e + 6) = (ushort)kb.deviceId;
                    *(double*)(e + 8) = internalTime;
                    *(int*)(e + 20) = 0x4B455953;          // 'KEYS' keyboard state
                    *(uint*)(e + 24) = (uint)byteIndex;
                    e[28] = value;
                    UnityEngine.InputSystem.LowLevel.InputEventPtr ptr = (UnityEngine.InputSystem.LowLevel.InputEvent*)e;
                    InputSystem.QueueEvent(ptr);
                }
            }
            catch (Exception e) { if (!_mouseErr) { _mouseErr = true; Plugin.L.LogWarning("Keybinds: mouse button failed: " + e.Message); } }
        }

        private static bool _mouseErr;

        /// Time of the latest keyboard event, in the input system's own event clock.
        private static double _lastKeyboardTime;

        /// Keyboard events keep their times in order: a spare-key event stamped before a key that the game already
        /// handled makes it end held notes early or skip taps ("Cannot rebase sustain to an earlier tick").
        private static unsafe void OnKeyboardEvent(UnityEngine.InputSystem.LowLevel.InputEventPtr ev)
        {
            var raw = (byte*)ev.data;
            if (raw == null) return;
            double* time = (double*)(raw + 8);
            bool ours = *(int*)raw == 0x444C5441 && *(int*)(raw + 20) == 0x4B455953
                        && (*(uint*)(raw + 24) == 14 || *(uint*)(raw + 24) == 15);
            if (ours && *time < _lastKeyboardTime) *time = _lastKeyboardTime;
            else if (*time > _lastKeyboardTime) _lastKeyboardTime = *time;
            if (!ours) KeepHeldMouseKeys(ev);
        }

        /// A key pressed between a click and its spare-key event can make the game skip that event as out of date,
        /// and a real keyboard event can carry the whole keyboard state, which would release a held mouse button
        /// mid-note. So every real keyboard state event also carries the mouse buttons' current state.
        /// (Never re-stamp the spare-key event with a later time: the keyboard then ignores real key presses.)
        private static unsafe void KeepHeldMouseKeys(UnityEngine.InputSystem.LowLevel.InputEventPtr ev)
        {
            var raw = (byte*)ev.data;
            if (raw == null || *(int*)raw != 0x53544154) return;   // 'STAT' full state events only
            if (*(int*)(raw + 20) != 0x4B455953) return;            // 'KEYS'
            int stateSize = *(ushort*)(raw + 4) - 24;
            byte* state = raw + 24;
            for (int i = 0; i < MouseButtons.Length; i++)
            {
                int key = FirstSpareKey + i;
                if (key / 8 >= stateSize) continue;
                byte bit = (byte)(1 << (key % 8));
                if ((_mouseDown & (1 << i)) != 0) state[key / 8] |= bit;
                else state[key / 8] &= (byte)~bit;
            }
        }

        // The game's own button prompts would call the spare keys "F20", cut to "F2": show the mouse button instead.
        // The highway's lane buttons show key pictures, so these must be names the game has pictures for.
        private static readonly string[] MouseGlyphs = { "L", "R", "M", "F", "B" };
        private static bool _glyphsLogged, _refreshing;
        private static readonly List<RebirthClient.Common.Input.Glyphs.Sources.KeyboardGlyphSource> _glyphSources = new();

        /// Has the game rebuild its key pictures, so the renamed spare keys pick up the L / R pictures.
        /// (Writing pictures into the game's list from here doesn't work: the entries come out empty.)
        private static void RefreshGlyphSources()
        {
            if (_refreshing) return;
            _refreshing = true;
            try
            {
                _glyphSources.RemoveAll(g => g == null || g.WasCollected);
                foreach (var g in _glyphSources) g.RefreshGlyphs();
            }
            catch (Exception e) { Plugin.L.LogWarning("Keybinds: refreshing button prompts: " + e.Message); }
            finally { _refreshing = false; }
        }

        /// Keys take their names from Windows ("F20") whenever the keyboard refreshes: rename the spare keys
        /// after it, so every button prompt in the game (like the lane labels on the highway) says LM / RM.
        private static void KeyRefreshPostfix(KeyControl __instance) { if (_hooked) RenameSpareKey(__instance); }

        private static void RenameSpareKey(InputControl c)
        {
            try
            {
                var n = c?.name;
                if (n == null || n.Length != 3 || n[0] != 'f' || n[1] != '2' || n[2] < '0' || n[2] > '4') return;
                var g = MouseGlyphs[n[2] - '0'];
                c.m_DisplayName = g; c.m_DisplayNameFromLayout = g; c.m_ShortDisplayName = g; c.m_ShortDisplayNameFromLayout = g;
            }
            catch { }
        }

        private static void RenameSpareKeys()
        {
            var kb = Keyboard.current;
            if (kb == null) return;
            for (int i = 0; i < MouseButtons.Length; i++) RenameSpareKey(kb.TryGetChildControl("f" + (20 + i)));
        }

        private static void GlyphsPostfix(RebirthClient.Common.Input.Glyphs.Sources.KeyboardGlyphSource __instance)
        {
            try
            {
                var dict = __instance?._resolvedGlyphs;
                var pics = __instance?._glyphsByDisplayName;
                if (dict == null) return;
                var keys = new List<string>();
                foreach (var kv in dict) keys.Add(kv.Key);
                if (!_glyphsLogged && pics != null)
                {
                    _glyphsLogged = true;
                    var names = new List<string>();
                    foreach (var kv in pics) names.Add(kv.Key);
                    Plugin.L.LogInfo($"Keybinds: key pictures: {string.Join(" ", names)}; prompts like: {string.Join(" ", keys.Take(6))}");
                }
                if (!_glyphSources.Any(g => g.Pointer == __instance.Pointer)) _glyphSources.Add(__instance);
            }
            catch (Exception e) { Plugin.L.LogWarning("Keybinds: mouse button prompts: " + e.Message); }
        }

        private static void CreatePostfix(RebirthClient.Common.Input.Actions.PlayerActions __result)
        {
            try
            {
                var asset = __result?._asset;
                if (asset == null) return;
                if (_defaults == null)
                {
                    _defaults = Parse(asset.ToJson());
                    File.WriteAllText(System.IO.Path.Combine(Plugin.DataDir, "keybinds-all-defaults.txt"),
                        string.Join(Environment.NewLine, _defaults.Select(b => $"{b.Id} = {b.Path}    [{b.Groups}]")));
                    LoadOverrides(true);
                    if (!File.Exists(_file)) Save();
                    DumpDevices();
                }
                else LoadOverrides(false);
                _live.RemoveAll(a => a == null || a.WasCollected);
                _live.Add(asset);
                HookMouse();
                int applied = ApplyAll(asset);
                if (applied > 0) Plugin.L.LogInfo($"Keybinds: {applied} custom binding(s) applied.");
            }
            catch (Exception e) { Plugin.L.LogWarning($"Keybinds failed: {e.Message}"); }
        }

        public static void DumpDevices()
        {
            try
            {
                var sb = new StringBuilder();
                for (int id = 0; id < 1024; id++)
                {
                    InputDevice d = null;
                    try { d = InputSystem.GetDeviceById(id); } catch { }
                    if (d == null) continue;
                    sb.AppendLine($"{id}\t{d.layout}\t{d.displayName}\t{d.path}");
                }
                File.WriteAllText(System.IO.Path.Combine(Plugin.DataDir, "input-devices.txt"), sb.ToString());
            }
            catch (Exception e) { Plugin.L.LogWarning("Keybinds: device list failed: " + e.Message); }
        }

        private static int ApplyAll(InputActionAsset asset)
        {
            int n = 0;
            foreach (var b in _defaults)
            {
                string path = Effective(b);
                if (path == b.Path) continue;
                if (Apply(asset, b, path)) n++;
            }
            return n;
        }

        /// The path a binding really gets. The same key twice on one action (a rebind landing on the
        /// action's own second key) can leave the action stuck held when the key is spammed, so any
        /// repeat after the first is switched off.
        private static string Effective(Binding b)
        {
            string path = b.Current;
            if (!TiltEnabled.Value && b.Map == "FiveFretGuitar" && b.Action == "Tilt") return "none";
            if (path == "none") return path;
            foreach (var o in _defaults)
            {
                if (ReferenceEquals(o, b)) break; // only earlier bindings count
                if (o.Map == b.Map && o.Action == b.Action && o.Groups == b.Groups
                    && string.Equals(o.Current, path, StringComparison.OrdinalIgnoreCase)) return "none";
            }
            return path;
        }

        private static bool Apply(InputActionAsset asset, Binding b, string path)
        {
            var action = asset.FindAction(b.Map + "/" + b.Action, false);
            if (action == null) return false;
            path = Resolve(path);
            InputActionRebindingExtensions.ApplyBindingOverride(action, b.Index, path == "none" ? "" : path);
            return true;
        }

        private static void ReapplyLive(IEnumerable<Binding> changed)
        {
            _live.RemoveAll(a => a == null || a.WasCollected);
            // Every binding of each changed action: switching off a repeated key depends on its siblings.
            var actions = new HashSet<string>(changed.Select(b => b.Map + "/" + b.Action));
            var all = _defaults.Where(b => actions.Contains(b.Map + "/" + b.Action)).ToList();
            foreach (var a in _live)
                foreach (var b in all)
                {
                    try { Apply(a, b, Effective(b)); } catch (Exception e) { Plugin.L.LogWarning($"Keybinds: apply failed: {e.Message}"); }
                }
        }

        public static void SetTilt(bool enabled)
        {
            TiltEnabled.Value = enabled;
            Plugin.Cfg.Save();
            if (_defaults != null) ReapplyLive(_defaults.Where(b => b.Map == "FiveFretGuitar" && b.Action == "Tilt"));
        }

        public static IEnumerable<Binding> BindingsOf(ActionInfo a) =>
            _defaults == null ? Enumerable.Empty<Binding>() : _defaults.Where(b => b.Map == a.Map && b.Action == a.Action);

        public static string Describe(ActionInfo a)
        {
            var all = BindingsOf(a).ToList();
            if (all.Count == 0) return "-";
            var key = all.FirstOrDefault(b => b.Prefix == "<Keyboard>" && b.Groups.Contains("Default"))
                      ?? all.FirstOrDefault(b => b.Prefix == "<Keyboard>");
            var parts = new List<string>();
            if (key != null) parts.Add((key.Current.StartsWith("<Mouse>") ? "Mouse " : "Key ") + Label(key.Current));
            foreach (var g in all.Where(b => b.Prefix != "<Keyboard>" && _overrides.ContainsKey(b.Id)).GroupBy(b => b.Prefix))
            {
                var cur = g.First().Current;
                parts.Add(DeviceWord(g.Key) + " " + Label(cur));
            }
            return parts.Count == 0 ? "Default" : string.Join("   ", parts);
        }

        private static string DeviceWord(string prefix) => prefix switch
        {
            "<Gamepad>" => "Pad",
            "<MidiDevice>" => "MIDI",
            "<FiveFretGuitar>" => "Guitar",
            "<FourLaneDrums>" => "Drums",
            _ => prefix.Trim('<', '>')
        };

        public static string Label(string path)
        {
            if (string.IsNullOrEmpty(path) || path == "none") return "None";
            int gt = path.IndexOf('>');
            var key = gt >= 0 ? path.Substring(gt + 1).TrimStart('/') : path;
            if (key.StartsWith("note") && int.TryParse(key.Substring(4), out var note)) return "Note " + note;
            return Words(key.Replace("/", " ")).ToUpperInvariant();
        }

        public static string Words(string s)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '_') { sb.Append(' '); continue; }
                if (i > 0 && char.IsUpper(c) && !char.IsUpper(s[i - 1]) && s[i - 1] != ' ') sb.Append(' ');
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        public static void ResetAll()
        {
            if (_defaults == null) return;
            var changed = _defaults.Where(b => _overrides.ContainsKey(b.Id)).ToList();
            _overrides.Clear();
            ReapplyLive(changed);
            Save();
            Plugin.L.LogInfo("Keybinds: reset to defaults.");
        }

        public static void ResetAction(ActionInfo a)
        {
            var changed = BindingsOf(a).Where(b => _overrides.ContainsKey(b.Id)).ToList();
            foreach (var b in changed) _overrides.Remove(b.Id);
            ReapplyLive(changed);
            Save();
        }

        public static void BeginCapture(ActionInfo a, Action<string> done)
        {
            _capture = a;
            _captureDone = done;
            _armed = false;
            _controls = null;
            _captureStart = Time.unscaledTime;
            SetMenuMaps(false);
        }

        private static void EndCapture(string result)
        {
            var done = _captureDone;
            _capture = null;
            _captureDone = null;
            _controls = null;
            SetMenuMaps(true);
            try { done?.Invoke(result); } catch (Exception e) { Plugin.L.LogWarning("Keybinds: " + e.Message); }
        }

        private static void SetMenuMaps(bool enabled)
        {
            _live.RemoveAll(a => a == null || a.WasCollected);
            foreach (var a in _live)
            {
                try
                {
                    var map = a.FindActionMap("Menu", false);
                    if (map == null) continue;
                    if (enabled) map.Enable(); else map.Disable();
                }
                catch { }
            }
        }

        private static List<(InputControl, ButtonControl, float)> CollectControls()
        {
            var list = new List<(InputControl, ButtonControl, float)>();
            for (int id = 0; id < 1024; id++)
            {
                InputDevice d = null;
                try { d = InputSystem.GetDeviceById(id); } catch { }
                if (d == null) continue;
                var layout = d.layout ?? "";
                if (layout.Contains("Pen") || layout.Contains("Touch")) continue;
                bool mouse = layout.Contains("Mouse");
                try
                {
                    var all = d.allControls;
                    var arr = all.m_Array;
                    int start = all.m_StartIndex, n = all.m_Length;
                    for (int i = 0; i < n; i++)
                    {
                        var c = arr[start + i];
                        if (c == null || c.synthetic || c.noisy) continue;
                        if (c.name == "anyKey") continue;
                        if (!mouse && c.name.Length == 3 && c.name[0] == 'f' && c.name[1] == '2' && c.name[2] >= '0' && c.name[2] <= '4') continue; // spare keys the mouse presses
                        var b = c.TryCast<ButtonControl>();
                        if (mouse && (b == null || !c.name.EndsWith("Button"))) continue; // mouse buttons only, not movement or scroll
                        float mag = 0;
                        try { mag = c.EvaluateMagnitude(); } catch { }
                        list.Add((c, b, mag));
                    }
                }
                catch (Exception e) { Plugin.L.LogWarning($"Keybinds: controls of {layout}: {e.Message}"); }
            }
            return list;
        }

        public static void PollCapture()
        {
            if (_capture == null) return;
            try
            {
                if (Time.unscaledTime - _captureStart > 10f) { EndCapture(null); return; }
                _controls ??= CollectControls();
                if (!_armed)
                {
                    bool anyHeld = _controls.Any(x => x.b != null && x.b.isPressed);
                    if (!anyHeld)
                    {
                        _armed = true;
                        for (int i = 0; i < _controls.Count; i++)
                        {
                            var x = _controls[i];
                            float m = 0;
                            try { m = x.c.EvaluateMagnitude(); } catch { }
                            _controls[i] = (x.c, x.b, m);
                        }
                    }
                    return;
                }
                foreach (var (c, b, baseline) in _controls)
                {
                    bool hit = false;
                    if (b != null) hit = b.wasPressedThisFrame;
                    else if (_capture.Axis)
                    {
                        float m = 0;
                        try { m = c.EvaluateMagnitude(); } catch { }
                        hit = Math.Abs(m - baseline) > 0.5f;
                    }
                    if (!hit) continue;
                    if (c.device?.layout != null && c.device.layout.Contains("Keyboard") && c.name == "escape") { EndCapture(null); return; }
                    var a = _capture;
                    if ((c.device?.layout ?? "").Contains("Mouse")) IgnoreRowClicksUntil = Time.unscaledTime + 1f;
                    string label = Bind(a, c);
                    EndCapture(label);
                    return;
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning($"Keybinds: capture failed: {e.Message}");
                EndCapture(null);
            }
        }

        private static string Bind(ActionInfo a, InputControl c)
        {
            var mine = BindingsOf(a).ToList();
            string devicePath = c.device.path ?? "";
            string rel = c.path.StartsWith(devicePath) ? c.path.Substring(devicePath.Length) : "/" + c.name;
            string chosen = null, pathPrefix = null;
            bool isMouse = (c.device.layout ?? "").Contains("Mouse");
            if (isMouse)
            {
                // Actions have no mouse bindings of their own: a mouse button takes the keyboard key's place.
                if (mine.Any(b => b.Prefix == "<Keyboard>")) { chosen = "<Keyboard>"; pathPrefix = "<Mouse>"; rel = "/" + c.name; }
            }
            else
                foreach (var prefix in mine.Select(b => b.Prefix).Where(p => p.Length > 0).Distinct())
                {
                    try { if (InputControlPath.Matches(prefix + rel, c)) { chosen = prefix; break; } } catch { }
                }
            if (chosen == null)
            {
                Plugin.L.LogWarning($"Keybinds: {c.path} ({c.device.layout}) is not a device type this action supports.");
                return null;
            }
            string path = (pathPrefix ?? chosen) + rel;
            var changed = new List<Binding>();
            foreach (var g in mine.Where(b => b.Prefix == chosen).GroupBy(b => b.Groups))
            {
                bool first = true;
                foreach (var b in g)
                {
                    if (first) { SetOverride(b, path); changed.Add(b); first = false; }
                    else if (chosen == "<MidiDevice>") { SetOverride(b, "none"); changed.Add(b); }
                }
            }
            // A control does one thing per instrument: take it off any other action that had it
            // (e.g. a drum pad rebound to the button another pad used still played that other pad).
            var taken = new List<string>();
            foreach (var other in _defaults.Where(b => b.Map == a.Map && b.Action != a.Action && b.Prefix == chosen))
            {
                if (!string.Equals(other.Current, path, StringComparison.OrdinalIgnoreCase)) continue;
                SetOverride(other, "none"); changed.Add(other);
                if (!taken.Contains(other.Action)) taken.Add(other.Action);
            }
            if (taken.Count > 0) Plugin.L.LogInfo($"Keybinds: {path} removed from {string.Join(", ", taken)}");
            ReapplyLive(changed);
            Save();
            if (isMouse) HookMouse();
            Plugin.L.LogInfo($"Keybinds: {a.Map}/{a.Action} = {path}");
            LogControls(a);
            return path;
        }

        public static void LogControls(ActionInfo a)
        {
            foreach (var asset in _live)
            {
                try
                {
                    var action = asset.FindAction(a.Map + "/" + a.Action, false);
                    if (action == null) continue;
                    var ctl = action.controls;
                    var arr = ctl.m_Array;
                    var names = new List<string>();
                    for (int i = 0; i < ctl.m_Length; i++) names.Add(arr[ctl.m_StartIndex + i]?.path ?? "?");
                    Plugin.L.LogInfo($"Keybinds: {a.Map}/{a.Action} now listens to: {string.Join(", ", names)}");
                }
                catch (Exception e) { Plugin.L.LogWarning("Keybinds: controls check failed: " + e.Message); }
            }
        }

        private static void SetOverride(Binding b, string path)
        {
            if (path == b.Path) _overrides.Remove(b.Id);
            else _overrides[b.Id] = path;
        }

        private static List<Binding> Parse(string json)
        {
            var list = new List<Binding>();
            using var doc = JsonDocument.Parse(json);
            foreach (var map in doc.RootElement.GetProperty("maps").EnumerateArray())
            {
                string mapName = map.GetProperty("name").GetString();
                var perAction = new Dictionary<string, int>();
                foreach (var b in map.GetProperty("bindings").EnumerateArray())
                {
                    string action = b.TryGetProperty("action", out var a) ? a.GetString() : "";
                    int idx = perAction.TryGetValue(action, out var n) ? n : 0;
                    perAction[action] = idx + 1;
                    bool composite = b.TryGetProperty("isComposite", out var c) && c.GetBoolean();
                    string path = b.TryGetProperty("path", out var p) ? p.GetString() : "";
                    if (composite || string.IsNullOrEmpty(path)) continue;
                    list.Add(new Binding { Map = mapName, Action = action, Index = idx, Path = path, Groups = b.TryGetProperty("groups", out var g) ? g.GetString() : "" });
                }
            }
            return list;
        }

        private static void Save()
        {
            if (_defaults == null) return;
            var sb = new StringBuilder();
            sb.AppendLine("; Stage Tour Enhanced keybinds. Set these in the game (Settings > Mod) or edit here and restart.");
            sb.AppendLine("; Only changed bindings are listed. Paths use Unity Input System names, e.g. <Keyboard>/a, <Gamepad>/buttonSouth, <MidiDevice>/note036.");
            sb.AppendLine("; 'none' switches a binding off. Delete a line (or this file) to go back to the default.");
            foreach (var group in _defaults.Where(b => _overrides.ContainsKey(b.Id)).GroupBy(b => b.Map))
            {
                sb.AppendLine();
                sb.AppendLine("[" + group.Key + "]");
                foreach (var b in group) sb.AppendLine($"{b.Id} = {_overrides[b.Id]}    ; default {b.Path} [{b.Groups}]");
            }
            File.WriteAllText(_file, sb.ToString());
            _loadedAt = File.GetLastWriteTimeUtc(_file);
        }

        private static void LoadOverrides(bool force)
        {
            if (!File.Exists(_file)) { _overrides.Clear(); return; }
            var stamp = File.GetLastWriteTimeUtc(_file);
            if (!force && stamp == _loadedAt) return;
            _loadedAt = stamp;
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var defaults = _defaults?.ToDictionary(b => b.Id, b => b.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(_file))
            {
                var line = raw;
                int sc = line.IndexOf(';');
                if (sc >= 0) line = line.Substring(0, sc);
                line = line.Trim();
                if (line.Length == 0 || line.StartsWith("[")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var id = line.Substring(0, eq).Trim();
                var path = line.Substring(eq + 1).Trim();
                if (path.Length == 0) continue;
                if (defaults != null && (!defaults.TryGetValue(id, out var def) || def == path)) continue;
                d[id] = path;
            }
            _overrides = d;
        }
    }
}
