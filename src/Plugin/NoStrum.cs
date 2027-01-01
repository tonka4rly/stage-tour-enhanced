using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using BepInEx.Configuration;
using HarmonyLib;
using RebirthCommon.Info;
using RebirthCommon.Input;
using RebirthCommon.Parsing.Guitar;
using CallbackContext = UnityEngine.InputSystem.InputAction.CallbackContext;
using Keyboard = UnityEngine.InputSystem.Keyboard;
using PlayerController = RebirthClient.Gameplay.Controllers.PlayerController;
using PlayerInputs = RebirthClient.Common.Input.InputManager.PlayerInputs;

namespace StageTourEnhanced
{
    /// <summary>
    /// Keyboard auto-strum for the five-fret guitar and bass: no strum key needed. When a fret key press
    /// makes the held frets match the next note of the chart (all of a chord's frets, or the note's fret as
    /// the highest one held), the mod strums at that key press's time. A partly pressed chord waits for its
    /// last fret, and presses with no matching note nearby don't strum, so they don't break the streak.
    /// The chart and the modifiers are left alone; open notes still need the strum key, tap notes need no
    /// strum, and the arcade (4/5-lane) parts are not touched.
    /// </summary>
    internal static class NoStrum
    {
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<int> WindowMs;

        private const string FretPrefix = "RebirthClient_Common_Input_Actions_IFiveFretGuitarActions_";
        private const string HandlerMethod = "RebirthClient_Common_Input_IGameplayInputHandler_OnGameplayInput";
        private static readonly string[] FretMethods = { "OnGreen", "OnRed", "OnYellow", "OnBlue", "OnOrange" };
        private const byte OpenBit = 1;   // GuitarLaneMask: Open = 1, Green = 2 ... Orange = 32
        private const byte StyleTap = 2;  // GuitarNoteStyle: Strum = 0, Hopo = 1, Tap = 2

        // Players (Il2Cpp pointers) whose fret keys come from a keyboard.
        private static readonly HashSet<IntPtr> _keyboardPlayers = new();
        private static bool _injecting, _warned;

        // The notes of the part being played, read from the chart once per song, part and difficulty.
        private sealed class Part
        {
            public string Key;
            public long[] Micros;
            public byte[] Mask, Style;
            public byte Held;        // frets held right now, as a GuitarLaneMask
            public int Done = -1;    // last note strummed for
            public long DoneMicros;
        }
        private static readonly Dictionary<IntPtr, Part> _parts = new();

        // The fret methods take a CallbackContext by value. On native Linux, a patched method gets such a struct
        // garbled (it's passed in registers there), and the game crashes on the first fret press. So they are left
        // alone there, and the player's own device tells whether they play on a keyboard.
        private static readonly bool FretHooks = !OperatingSystem.IsLinux();
        private static Harmony _harmony;
        private static bool _handlerHooked;

        public static void Init(ConfigFile config, Harmony harmony)
        {
            Enabled = config.Bind("Controls", "KeyboardNoStrum", false,
                "Keyboard: the guitar and bass strum by themselves when the frets you press match the next note. Open notes still use the strum key.");
            WindowMs = config.Bind("Controls", "KeyboardNoStrumWindowMs", 100,
                "Keyboard auto-strum: how far (in milliseconds) before or after a note a fret press still strums for it.");

            _harmony = harmony;
            if (!FretHooks)
            {
                // Only hook the game's input once the option is on: nothing else needs it.
                Enabled.SettingChanged += (_, _) => HookHandlerIfEnabled();
                HookHandlerIfEnabled();
                return;
            }

            var methods = AccessTools.GetDeclaredMethods(typeof(PlayerInputs));
            int frets = 0;
            foreach (var name in FretMethods)
            {
                var m = methods.FirstOrDefault(x => x.Name == FretPrefix + name);
                if (m == null) continue;
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(NoStrum), nameof(FretKeyPrefix)));
                frets++;
            }
            bool handler = HookHandler();
            if (frets < FretMethods.Length || !handler)
                Plugin.L.LogWarning($"Keyboard auto-strum: {frets}/{FretMethods.Length} fret hooks, input hook {(handler ? "found" : "missing")}.");
        }

        private static void HookHandlerIfEnabled()
        {
            if (!Enabled.Value || _handlerHooked) return;
            try
            {
                if (HookHandler()) Plugin.L.LogInfo("Keyboard auto-strum: on, going by each player's device.");
                else Plugin.L.LogWarning("Keyboard auto-strum: input hook missing.");
            }
            catch (Exception e) { Warn(e); }
        }

        private static bool HookHandler()
        {
            // Every gameplay input reaches the controller through this interface method, with its time
            // already in song time; inputs handed to it here are played like real ones. (HandleGameplayButton
            // and SendGameplayInput are inlined in the Windows build, so patches on them never run there.)
            var handler = AccessTools.GetDeclaredMethods(typeof(PlayerController)).FirstOrDefault(x => x.Name == HandlerMethod);
            if (handler == null) return false;
            _harmony.Patch(handler, postfix: new HarmonyMethod(typeof(NoStrum), nameof(InputPostfix)));
            return _handlerHooked = true;
        }

        /// Whether this player's inputs come from a keyboard, by the device the game gave them.
        private static bool HasKeyboard(IntPtr player)
        {
            var input = RebirthClient.Common.GlobalVariables.Input;
            int count = input?._playerInputs?.Length ?? 0;
            for (int i = 0; i < count; i++)
            {
                var inputs = input.GetPreferredInputs(i);
                if (inputs?.Player?.Pointer == player) return inputs.Device?.TryCast<Keyboard>() != null;
            }
            return false;
        }

        // Remembers which players are pressing frets on a keyboard. Runs on every fret press and release,
        // before the game handles it, and goes by the device of that key press: a press on a guitar
        // controller always turns auto-strum off for that player, whatever their main device is.
        private static void FretKeyPrefix(PlayerInputs __instance, CallbackContext __0)
        {
            try
            {
                if (!Enabled.Value) return;
                var player = __instance.Player;
                if (player == null) return;
                bool keyboard = PressedOnKeyboard(__0) ?? __instance.Device?.TryCast<Keyboard>() != null;
                if (keyboard) _keyboardPlayers.Add(player.Pointer);
                else _keyboardPlayers.Remove(player.Pointer);
            }
            catch (Exception e) { Warn(e); }
        }

        // The device of the control that fired the callback, if the context has one.
        private static bool? PressedOnKeyboard(CallbackContext ctx)
        {
            try
            {
                var device = ctx.control?.device;
                return device == null ? null : device.TryCast<Keyboard>() != null;
            }
            catch { return null; }
        }

        private static void InputPostfix(PlayerController __instance, ref GameInput __0)
        {
            if (_injecting || !Enabled.Value) return;
            try
            {
                var input = __0;
                if (input.Action < (int)GuitarAction.Green || input.Action > (int)GuitarAction.Orange) return;
                var player = __instance.Player?.Pointer ?? IntPtr.Zero;
                if (player == IntPtr.Zero || !(FretHooks ? _keyboardPlayers.Contains(player) : HasKeyboard(player))) return;
                var sel = __instance.Part;
                if (sel.Instrument != Instrument.FiveFretGuitar && sel.Instrument != Instrument.FiveFretRhythm) return;
                var part = PartFor(__instance, sel);
                if (part == null) return;

                byte bit = (byte)(2 << input.Action);
                bool pressed = input.Value >= 0.5f;
                part.Held = pressed ? (byte)(part.Held | bit) : (byte)(part.Held & ~bit);
                if (!pressed) return;

                long t = (long)Math.Round(input.Time.ToSeconds() * 1_000_000);
                long window = WindowMs.Value * 1000L;
                if (part.Done >= 0 && t < part.DoneMicros - 1_000_000) part.Done = -1; // the song went back (restart, practice)

                // The first note not strummed yet that isn't already too late for this press.
                int i = Array.BinarySearch(part.Micros, t - window);
                if (i < 0) i = ~i;
                if (i <= part.Done) i = part.Done + 1;
                if (i >= part.Micros.Length || part.Micros[i] > t + window) return;

                byte need = part.Mask[i];
                if ((need & OpenBit) != 0 || part.Style[i] == StyleTap) return; // open: strum key; tap: no strum needed
                if (!Matches(part.Held, need)) return;                           // a chord still missing frets waits

                part.Done = i;
                part.DoneMicros = part.Micros[i];
                _injecting = true;
                var press = new GameInput(input.Time, (int)GuitarAction.StrumDown, true);
                __instance.RebirthClient_Common_Input_IGameplayInputHandler_OnGameplayInput(ref press);
                var release = new GameInput(input.Time, (int)GuitarAction.StrumDown, false);
                __instance.RebirthClient_Common_Input_IGameplayInputHandler_OnGameplayInput(ref release);
            }
            catch (Exception e) { Warn(e); }
            finally { _injecting = false; }
        }

        // Chords need exactly their frets; a single note needs its fret as the highest one held (lower frets may be held).
        private static bool Matches(byte held, byte need)
        {
            if (BitOperations.PopCount(need) > 1) return held == need;
            return held != 0 && 1 << (31 - BitOperations.LeadingZeroCount((uint)held)) == need;
        }

        private static unsafe Part PartFor(PlayerController controller, InstrumentSelection sel)
        {
            var chart = controller.Chart;
            if (chart == null) return null;
            string key = $"{chart.Pointer}/{sel.Instrument}/{sel.Difficulty}";
            if (_parts.TryGetValue(controller.Pointer, out var part) && part.Key == key) return part;

            var track = sel.Instrument == Instrument.FiveFretRhythm ? chart.FiveFretRhythm : chart.FiveFretGuitar;
            var diff = sel.Difficulty switch
            {
                Difficulty.Beginner or Difficulty.Easy => track.Easy,
                Difficulty.Medium => track.Medium,
                Difficulty.Hard => track.Hard,
                _ => track.Expert,
            };
            var notes = diff.Notes;
            int n = Raw.TimedLength(notes);
            long* micros = Raw.TimedMicros(notes);
            byte* el = (byte*)Raw.TimedElements(notes);
            int size = Il2CppLayout.ValueSize<GuitarNote>();
            int oMask = Il2CppLayout.ValueFieldOffset<GuitarNote>("LaneMask");
            int oStyle = Il2CppLayout.ValueFieldOffset<GuitarNote>("Style");

            part = new Part { Key = key, Micros = new long[n], Mask = new byte[n], Style = new byte[n] };
            for (int k = 0; k < n; k++)
            {
                part.Micros[k] = micros[k];
                part.Mask[k] = el[k * size + oMask];
                part.Style[k] = el[k * size + oStyle];
            }
            _parts[controller.Pointer] = part;
            return part;
        }

        private static void Warn(Exception e)
        {
            if (_warned) return;
            _warned = true;
            Plugin.L.LogWarning("Keyboard auto-strum: " + e);
        }
    }
}
