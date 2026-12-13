using System;
using System.Collections.Generic;
using System.Linq;

namespace StageTourEnhanced.Charts
{
    public static class GameBits
    {
        public const byte StyleStrum = 0, StyleHopo = 1, StyleTap = 2;

        public const byte Kick = 1, Snare = 2, YellowPad = 4, BluePad = 8, GreenPad = 16, YellowCym = 32, BlueCym = 64, GreenCym = 128;

        public const byte PlusKickOnly = 1, NonPlusKickOnly = 2, Flam = 4;
    }

    public struct SustainOut { public byte Mask; public long EndTick; public long EndMicros; }

    public sealed class GuitarNoteOut
    {
        public long Tick, Micros;
        public byte Mask;
        public byte Style;
        public readonly List<SustainOut> Sustains = new();
    }

    public struct DrumNoteOut { public long Tick, Micros; public byte Lanes, Dynamics, Flags; }
    public struct RangeOut { public long StartMicros, EndMicros; }

    public sealed class FretPartOut
    {
        public readonly List<GuitarNoteOut>[] Diffs = { new(), new(), new(), new() };
        public readonly List<RangeOut> StarPower = new();
        public readonly List<RangeOut> Solos = new();
        public bool IsEmpty => Diffs.All(d => d.Count == 0);
    }

    public sealed class DrumPartOut
    {
        public readonly List<DrumNoteOut>[] Diffs = { new(), new(), new(), new() };
        public readonly List<RangeOut> StarPower = new();
        public readonly List<RangeOut> Solos = new();
        public readonly List<RangeOut> Fills = new();
        public bool IsEmpty => Diffs.All(d => d.Count == 0);
    }

    public sealed class ProcessedChart
    {
        public ChartData Source;
        public TempoMap Tempo;
        public readonly Dictionary<Part, FretPartOut> Frets = new();
        public DrumPartOut Drums;
        /// Gamepad/keyboard charts made from the guitar chart (PadLaneMask bits).
        public FretPartOut FourPad, FivePad;
        public readonly List<(long micros, string name)> Sections = new();
        public VocalsOut Vocals;
        public long LastNoteMicros;
        /// Which part the arcade charts come from, per section (when the arcade mix is on), for the log.
        public string ArcadeMixPlan;
    }

    public static class ChartProcessor
    {
        public static ProcessedChart Process(ChartData data, SongIni ini)
        {
            var tempo = new TempoMap(data);
            var outp = new ProcessedChart { Source = data, Tempo = tempo };

            foreach (var part in new[] { Part.Guitar, Part.Bass, Part.Rhythm })
            {
                var fp = new FretPartOut();
                for (int d = 0; d < 4; d++)
                    if (data.Frets.TryGetValue((part, (Diff)d), out var raw) && !raw.IsEmpty)
                        fp.Diffs[d] = ProcessFrets(data, raw, tempo, ini);
                if (fp.IsEmpty) continue;
                fp.StarPower.AddRange(Ranges(data.StarPower, part, tempo));
                fp.Solos.AddRange(Ranges(data.Solos, part, tempo));
                outp.Frets[part] = fp;
            }

            FretPartOut arcade = null;
            for (int d = 0; d < 4; d++)
                if (data.Frets.TryGetValue((Part.Arcade, (Diff)d), out var rawA) && !rawA.IsEmpty)
                    (arcade ??= new FretPartOut()).Diffs[d] = ProcessFrets(data, rawA, tempo, ini);
            if (arcade != null && outp.Frets.TryGetValue(Part.Guitar, out var g0))
            {
                arcade.StarPower.AddRange(g0.StarPower);
                arcade.Solos.AddRange(g0.Solos);
            }
            var padSource = arcade != null ? arcade
                          : outp.Frets.TryGetValue(Part.Guitar, out var lead) ? lead
                          : outp.Frets.TryGetValue(Part.Rhythm, out var rhy) ? rhy
                          : outp.Frets.TryGetValue(Part.Bass, out var bas) ? bas : null;
            // A hand-authored arcade chart wins; otherwise the arcade mix, when on, picks a part per section.
            if (arcade == null && ArcadeMix.Enabled)
            {
                var mixed = ArcadeMix.Build(data, tempo, raw => ProcessFrets(data, raw, tempo, ini), out var plan);
                if (mixed != null) { padSource = mixed; outp.ArcadeMixPlan = plan; }
            }
            outp.FourPad = PadConverter.Convert(padSource, 4);
            outp.FivePad = PadConverter.Convert(padSource, 5);

            if (data.Drums.Values.Any(d => !d.IsEmpty))
            {
                var dp = new DrumPartOut();
                for (int d = 0; d < 4; d++)
                    if (data.Drums.TryGetValue((Diff)d, out var raw) && !raw.IsEmpty)
                        dp.Diffs[d] = ProcessDrums(data, raw, tempo);
                dp.StarPower.AddRange(Ranges(data.StarPower, Part.Drums, tempo));
                dp.Solos.AddRange(Ranges(data.Solos, Part.Drums, tempo));
                foreach (var f in data.DrumFills) dp.Fills.Add(new RangeOut { StartMicros = tempo.ToMicros(f.Tick), EndMicros = tempo.ToMicros(f.EndTick) });
                outp.Drums = dp;
            }

            foreach (var s in data.Sections) outp.Sections.Add((tempo.ToMicros(s.Tick), s.Text));
            outp.Vocals = VocalProcessor.Process(data, tempo);

            long last = 0;
            foreach (var fp in outp.Frets.Values)
                foreach (var diff in fp.Diffs)
                    foreach (var n in diff)
                    {
                        last = Math.Max(last, n.Micros);
                        foreach (var s in n.Sustains) last = Math.Max(last, s.EndMicros);
                    }
            if (outp.Drums != null)
                foreach (var diff in outp.Drums.Diffs)
                    foreach (var n in diff) last = Math.Max(last, n.Micros);
            outp.LastNoteMicros = last;
            return outp;
        }

        private static IEnumerable<RangeOut> Ranges(Dictionary<Part, List<Phrase>> map, Part part, TempoMap tempo)
        {
            if (!map.TryGetValue(part, out var list)) yield break;
            foreach (var p in list.OrderBy(p => p.Tick))
                if (p.Length > 0)
                    yield return new RangeOut { StartMicros = tempo.ToMicros(p.Tick), EndMicros = tempo.ToMicros(p.EndTick) };
        }

        private static bool Covers(List<Phrase> phrases, long tick)
        {
            foreach (var p in phrases)
                if (tick >= p.Tick && tick < p.Tick + Math.Max(1, p.Length)) return true;
            return false;
        }

        public static long HopoThreshold(ChartData data, SongIni ini)
        {
            long freq = ini?.GetLong("hopo_frequency", 0) ?? 0;
            if (freq > 0) return freq;
            if (ini != null && ini.GetBool("eighthnote_hopo", false)) return data.Resolution / 2 + 1;
            return data.SourceFormat == "mid"
                ? (long)Math.Round(170.0 / 480.0 * data.Resolution)
                : (long)Math.Round(65.0 / 192.0 * data.Resolution);
        }

        public static long SustainCutoff(ChartData data, SongIni ini)
        {
            long cut = ini?.GetLong("sustain_cutoff_threshold", -1) ?? -1;
            if (cut >= 0) return cut;
            return data.SourceFormat == "mid" ? data.Resolution / 3 : 0;
        }

        private static List<GuitarNoteOut> ProcessFrets(ChartData data, FretTrackRaw raw, TempoMap tempo, SongIni ini)
        {
            long threshold = HopoThreshold(data, ini);
            long cutoff = SustainCutoff(data, ini);

            var chords = new SortedDictionary<long, Dictionary<int, long>>();
            foreach (var n in raw.Notes)
            {
                int lane = n.Lane;
                if (lane == 1 && raw.OpenPhrases.Count > 0 && Covers(raw.OpenPhrases, n.Tick)) lane = 0;
                if (!chords.TryGetValue(n.Tick, out var c)) chords[n.Tick] = c = new Dictionary<int, long>();
                c[lane] = Math.Max(c.TryGetValue(lane, out var l) ? l : 0, n.Length);
            }

            var result = new List<GuitarNoteOut>(chords.Count);
            byte prevMask = 0; long prevTick = long.MinValue;
            foreach (var (tick, lanesRaw) in chords)
            {
                var lanes = lanesRaw;
                if (lanes.ContainsKey(0) && lanes.Count > 1) { lanes = new Dictionary<int, long>(lanes); lanes.Remove(0); }

                byte mask = 0;
                foreach (var lane in lanes.Keys) mask |= (byte)(1 << lane);
                bool chord = lanes.Count > 1;

                bool natural = prevTick != long.MinValue && !chord && tick - prevTick <= threshold && mask != prevMask
                               && (prevMask & mask) == 0;
                bool hopo = natural;
                if (raw.ForceFlip.Contains(tick)) hopo = !natural;
                if (raw.ForceHopo.Count > 0 && Covers(raw.ForceHopo, tick)) hopo = true;
                if (raw.ForceStrum.Count > 0 && Covers(raw.ForceStrum, tick)) hopo = false;
                bool tap = raw.TapTicks.Contains(tick) || (raw.Tap.Count > 0 && Covers(raw.Tap, tick));

                var note = new GuitarNoteOut
                {
                    Tick = tick, Micros = tempo.ToMicros(tick), Mask = mask,
                    Style = tap ? GameBits.StyleTap : hopo ? GameBits.StyleHopo : GameBits.StyleStrum,
                };

                foreach (var group in lanes.Where(kv => kv.Value > cutoff).GroupBy(kv => kv.Value).OrderBy(g => g.Key))
                {
                    byte smask = 0;
                    foreach (var kv in group) smask |= (byte)(1 << kv.Key);
                    long end = tick + group.Key;
                    note.Sustains.Add(new SustainOut { Mask = smask, EndTick = end, EndMicros = tempo.ToMicros(end) });
                }

                result.Add(note);
                prevMask = mask; prevTick = tick;
            }
            return result;
        }

        private static List<DrumNoteOut> ProcessDrums(ChartData data, DrumTrackRaw raw, TempoMap tempo)
        {
            var byTick = new SortedDictionary<long, HashSet<int>>();
            foreach (var n in raw.Notes)
            {
                if (!byTick.TryGetValue(n.Tick, out var set)) byTick[n.Tick] = set = new HashSet<int>();
                set.Add(n.Lane);
            }
            foreach (var t in raw.DoubleKick) if (!byTick.ContainsKey(t)) byTick[t] = new HashSet<int>();

            bool fiveLane = data.FiveLaneDrums;
            bool chartFormat = data.SourceFormat == "chart";
            var result = new List<DrumNoteOut>(byTick.Count);

            foreach (var (tick, lanes) in byTick)
            {
                byte mask = 0, dyn = 0, flags = 0;

                var slots = new Dictionary<int, (bool cymbal, int srcLane)>();

                if (fiveLane)
                {
                    if (lanes.Contains(1)) slots[1] = (false, 1);
                    if (lanes.Contains(2)) slots[2] = (true, 2);
                    if (lanes.Contains(3)) slots[3] = (false, 3);
                    if (lanes.Contains(4)) slots[4] = (true, 4);
                    if (lanes.Contains(5))
                    {
                        if (!slots.ContainsKey(4)) slots[4] = (false, 5);
                        else if (!slots.ContainsKey(3)) slots[3] = (false, 5);
                    }
                }
                else
                {
                    foreach (var lane in lanes)
                    {
                        if (lane < 1 || lane > 4) continue;
                        bool cym = false;
                        if (lane >= 2)
                        {
                            if (chartFormat) cym = raw.CymbalMarkers.Contains((tick, lane));
                            else if (data.ProDrums) cym = !Covers(raw.TomMarkers[lane - 2], tick);
                        }
                        slots[lane] = (cym, lane);
                    }
                }

                bool regularKick = lanes.Contains(0);
                bool plusKick = raw.DoubleKick.Contains(tick);
                if (regularKick || plusKick) mask |= GameBits.Kick;
                if (plusKick && !regularKick) flags |= GameBits.PlusKickOnly;

                foreach (var (slot, (cym, src)) in slots)
                {
                    mask |= slot switch
                    {
                        1 => GameBits.Snare,
                        2 => cym ? GameBits.YellowCym : GameBits.YellowPad,
                        3 => cym ? GameBits.BlueCym : GameBits.BluePad,
                        _ => cym ? GameBits.GreenCym : GameBits.GreenPad,
                    };
                    int bit = slot - 1;
                    if (raw.Accents.Contains((tick, src))) dyn |= (byte)(1 << bit);
                    else if (raw.Ghosts.Contains((tick, src))) dyn |= (byte)(1 << (bit + 4));
                }

                if (raw.Flams.Count > 0 && Covers(raw.Flams, tick)) flags |= GameBits.Flam;
                if (mask == 0) continue;
                result.Add(new DrumNoteOut { Tick = tick, Micros = tempo.ToMicros(tick), Lanes = mask, Dynamics = dyn, Flags = flags });
            }
            return result;
        }
    }
}
