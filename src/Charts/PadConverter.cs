using System;
using System.Collections.Generic;
using System.Numerics;

namespace StageTourEnhanced.Charts
{
    /// Makes the game's 4-lane and 5-lane gamepad/keyboard charts from a five-fret guitar chart,
    /// since custom songs never come with them. Masks in the result use the game's PadLaneMask bits
    /// (Lane1 = 1 ... Lane5 = 16).
    public static class PadConverter
    {
        private const byte Open = 1, Green = 2, Red = 4, Yellow = 8, Blue = 16, Orange = 32;

        /// How many buttons a pad chord may need at once, per difficulty (Easy..Expert).
        private static readonly int[] MaxChord = { 1, 2, 2, 2 };

        /// Arcade long notes end when the next note starts (no holding one lane while playing others,
        /// which also left frets looking stuck), and anything shorter than this (µs) is just a tap.
        private const long MinSustainMicros = 250_000;

        /// Two notes closer than this (µs) on the same lane after the conversion are merged into one.
        private const long MinGapMicros = 45_000;

        public static FretPartOut Convert(FretPartOut src, int lanes)
        {
            if (src == null) return null;
            var outp = new FretPartOut();
            for (int d = 0; d < 4; d++)
            {
                var notes = src.Diffs[d];
                if (notes.Count == 0) continue;
                var shifted = lanes == 4 ? ShiftPlan(notes) : null;
                var list = outp.Diffs[d];
                for (int i = 0; i < notes.Count; i++)
                {
                    var n = notes[i];
                    bool shift = shifted != null && shifted[i];
                    byte mask = Limit(Map(n.Mask, lanes, shift), MaxChord[d], lanes);
                    if (mask == 0) continue;
                    if (list.Count > 0)
                    {
                        var prev = list[list.Count - 1];
                        if (n.Micros - prev.Micros < MinGapMicros && (prev.Mask & mask) != 0) continue;
                    }
                    var o = new GuitarNoteOut { Tick = n.Tick, Micros = n.Micros, Mask = mask, Style = 0 };
                    foreach (var s in n.Sustains)
                    {
                        byte sm = (byte)(Map(s.Mask, lanes, shift) & mask);
                        if (sm == 0) continue;
                        // Two source lanes can land on one pad lane: keep the longer sustain only.
                        bool merged = false;
                        for (int k = 0; k < o.Sustains.Count; k++)
                        {
                            var e = o.Sustains[k];
                            if ((e.Mask & sm) == 0) continue;
                            if (s.EndMicros > e.EndMicros) { e.EndTick = s.EndTick; e.EndMicros = s.EndMicros; }
                            e.Mask |= sm; o.Sustains[k] = e; merged = true; break;
                        }
                        if (!merged) o.Sustains.Add(new SustainOut { Mask = sm, EndTick = s.EndTick, EndMicros = s.EndMicros });
                    }
                    CutOverlappingSustains(list, o);
                    list.Add(o);
                }
            }
            for (int d = 0; d < 4; d++) ArcadeRechart.Apply(outp.Diffs[d], lanes, d);
            foreach (var list in outp.Diffs) TrimSustains(list);
            if (outp.IsEmpty) return null;
            outp.StarPower.AddRange(src.StarPower);
            outp.Solos.AddRange(src.Solos);
            return outp;
        }

        private static void TrimSustains(List<GuitarNoteOut> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var n = list[i];
                if (n.Sustains.Count == 0) continue;
                // One sustain for the whole note, ending at the next note at the latest.
                long endMicros = 0, endTick = 0;
                foreach (var su in n.Sustains) if (su.EndMicros > endMicros) { endMicros = su.EndMicros; endTick = su.EndTick; }
                if (i + 1 < list.Count && list[i + 1].Micros < endMicros) { endMicros = list[i + 1].Micros; endTick = list[i + 1].Tick; }
                n.Sustains.Clear();
                // One sustain per lane, like the game's own charts: a sustain covering two lanes never ends
                // when the buttons are let go, so both frets stay lit.
                if (endMicros - n.Micros >= MinSustainMicros)
                    for (int bit = 0; bit < 8; bit++)
                        if ((n.Mask & (1 << bit)) != 0)
                            n.Sustains.Add(new SustainOut { Mask = (byte)(1 << bit), EndTick = endTick, EndMicros = endMicros });
            }
        }

        /// A sustain still held on a lane that the next note uses is ended at that note.
        private static void CutOverlappingSustains(List<GuitarNoteOut> list, GuitarNoteOut next)
        {
            for (int j = list.Count - 1; j >= 0 && j >= list.Count - 8; j--)
            {
                var p = list[j];
                for (int k = 0; k < p.Sustains.Count; k++)
                {
                    var s = p.Sustains[k];
                    if (s.EndMicros > next.Micros && (s.Mask & next.Mask) != 0)
                    {
                        s.EndMicros = next.Micros; s.EndTick = next.Tick;
                        p.Sustains[k] = s;
                    }
                }
                p.Sustains.RemoveAll(s => s.EndMicros <= p.Micros);
            }
        }

        /// 5 frets onto 5 lanes is direct. Onto 4 lanes the chart slides: up a lane (G..B) near green
        /// notes, down a lane (R..O) near orange ones, so runs keep their shape.
        public static byte Map(byte frets, int lanes, bool shift)
        {
            if ((frets & ~Open) == 0) return (frets & Open) != 0 ? (byte)(lanes == 5 ? 4 : 2) : (byte)0; // open alone: a middle lane
            frets = (byte)(frets & ~Open);
            byte m = 0;
            if (lanes == 5)
            {
                if ((frets & Green) != 0) m |= 1;
                if ((frets & Red) != 0) m |= 2;
                if ((frets & Yellow) != 0) m |= 4;
                if ((frets & Blue) != 0) m |= 8;
                if ((frets & Orange) != 0) m |= 16;
                return m;
            }
            if ((frets & Green) != 0 && (frets & Orange) != 0)
            {
                // Both ends of the neck: keep both ends, squeeze the middle.
                m = 1 | 8;
                if ((frets & Red) != 0) m |= 2;
                if ((frets & (Yellow | Blue)) != 0) m |= 4;
                return m;
            }
            if (shift)
            {
                if ((frets & (Green | Red)) != 0) m |= 1;
                if ((frets & Yellow) != 0) m |= 2;
                if ((frets & Blue) != 0) m |= 4;
                if ((frets & Orange) != 0) m |= 8;
            }
            else
            {
                if ((frets & Green) != 0) m |= 1;
                if ((frets & Red) != 0) m |= 2;
                if ((frets & Yellow) != 0) m |= 4;
                if ((frets & (Blue | Orange)) != 0) m |= 8;
            }
            return m;
        }

        /// Which notes use the slid-down mapping on 4 lanes. Notes with orange (and no green) slide,
        /// notes with green don't, and the rest follow whichever of those is nearest in time.
        public static bool[] ShiftPlan(List<GuitarNoteOut> notes)
        {
            int n = notes.Count;
            var decided = new int[n]; // 1 shift, -1 no shift, 0 open question
            for (int i = 0; i < n; i++)
            {
                byte m = notes[i].Mask;
                bool g = (m & Green) != 0, o = (m & Orange) != 0;
                decided[i] = o && !g ? 1 : g && !o ? -1 : 0;
            }
            var plan = new bool[n];
            for (int i = 0; i < n; i++) if (decided[i] != 0) plan[i] = decided[i] > 0;
            int k = 0;
            while (k < n)
            {
                if (decided[k] != 0) { k++; continue; }
                int start = k; while (k < n && decided[k] == 0) k++;
                int end = k - 1; // ambiguous notes start..end
                int p = start - 1, q = k < n ? k : -1;
                bool before = p >= 0 ? decided[p] > 0 : q >= 0 && decided[q] > 0;
                bool after = q >= 0 ? decided[q] > 0 : before;
                int split = end + 1; // first note that takes the "after" side
                if (before != after)
                {
                    // Change over at the biggest pause in the run, never between two identical notes.
                    long best = -1;
                    for (int g = start; g <= end + 1; g++)
                    {
                        int a = g - 1; if (a < 0) continue;
                        long gap = notes[g].Micros - notes[a].Micros;
                        if (notes[g].Mask == notes[a].Mask) gap /= 4;
                        else if (Map(notes[a].Mask, 4, before) == Map(notes[g].Mask, 4, after)) gap /= 3; // two frets would share a lane
                        if (gap > best) { best = gap; split = g; }
                    }
                }
                for (int i = start; i <= end; i++) plan[i] = i < split ? before : after;
            }
            return plan;
        }

        /// Keeps a chord playable on a pad: the lowest and highest lanes survive.
        private static byte Limit(byte mask, int max, int lanes)
        {
            if (BitOperations.PopCount(mask) <= max) return mask;
            int low = BitOperations.TrailingZeroCount(mask);
            int high = 31 - BitOperations.LeadingZeroCount((uint)mask);
            if (max == 1) return (byte)(1 << low);
            return (byte)((1 << low) | (1 << high));
        }
    }
}
