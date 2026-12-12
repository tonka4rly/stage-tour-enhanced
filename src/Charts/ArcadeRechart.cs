using System;
using System.Collections.Generic;
using System.Numerics;

namespace StageTourEnhanced.Charts
{
    /// Re-charts the arcade (4-lane / 5-lane pad) charts that PadConverter makes from a guitar chart, so they
    /// play like the game's own pad charts: two thumbs on a controller, not five fingers on a guitar.
    ///
    /// The hand model comes from the official pad charts (Bite Me, Bittersweet, Baccarat, ABC, build
    /// 3057d8c1): on 5 lanes the left thumb plays lanes 1-3 (d-pad left/up/right) and the right thumb lanes 3-5
    /// (X/Y/B), so lane 3 (yellow) belongs to both; on 4 lanes the left thumb plays 1-2 and the right thumb 3-4.
    /// Official charts never chord two lanes of one thumb (5 lanes: no 1+2, no 4+5; 4 lanes: no 1+2, no 3+4), and
    /// fast passages alternate thumbs, with repeated fast notes on yellow, where both thumbs can take turns.
    ///
    /// Three passes, per difficulty:
    ///   1. Dense runs (a tremolo, a picked 16th run at high tempo) are thinned into chords for both thumbs or
    ///      into an oscillation between the thumbs, like the game's "Pump It" does with Misirlou's picking.
    ///   2. Fast repeats of one lane go to yellow (both thumbs taking turns) or swing between the two thumbs.
    ///   Passes 1 and 2 rotate their techniques through the song; arcade charts don't need to follow the guitar.
    ///   3. Fast notes alternate thumbs: a note the previous thumb would have to play again moves to the closest
    ///      lane of the other thumb, in the same direction (up/down) as the guitar line.
    ///   Chords one thumb cannot split are fixed at the end: the outer lane stays, the inner one moves across.
    public static class ArcadeRechart
    {
        /// Set from the plugin's config; PadConverter skips the re-chart when false.
        public static bool Enabled = true;

        // Per difficulty (Easy, Medium, Hard, Expert), in µs.
        /// Notes closer than this count as fast: the next one must go to the other thumb.
        private static readonly long[] FastGap = { 0, 200_000, 180_000, 160_000 };
        /// Runs of notes closer than this are dense and get thinned into chords.
        private static readonly long[] DenseGap = { 0, 140_000, 115_000, 100_000 };
        /// Thinned chords are at least this far apart.
        private static readonly long[] ThinnedGap = { 0, 280_000, 230_000, 190_000 };
        /// A dense run needs at least this many notes (shorter bursts are left to the alternation pass).
        private const int DenseRunMin = 6;
        /// Fast repeats of one lane need at least this many notes to move.
        private const int RepeatRunMin = 3;

        private enum Thumb { None, Left, Right, Both }

        private readonly struct Hands
        {
            public readonly int Lanes;
            public readonly byte Left, Right; // lane bits each thumb can reach
            public Hands(int lanes)
            {
                Lanes = lanes;
                if (lanes == 5) { Left = 1 | 2 | 4; Right = 4 | 8 | 16; }
                else { Left = 1 | 2; Right = 4 | 8; }
            }
            public byte Shared => (byte)(Left & Right);
            public byte Reach(Thumb t) => t == Thumb.Left ? Left : t == Thumb.Right ? Right : (byte)(Left | Right);
            public Thumb Natural(byte bit) => (bit & Shared) != 0 ? Thumb.Both : (bit & Left) != 0 ? Thumb.Left : Thumb.Right;
            /// True when the two lanes can be pressed by different thumbs.
            public bool Splits(byte a, byte b) => ((a & Left) != 0 && (b & Right) != 0) || ((a & Right) != 0 && (b & Left) != 0);
        }

        public static void Apply(List<GuitarNoteOut> notes, int lanes, int diff)
        {
            if (!Enabled || notes == null || notes.Count == 0 || (lanes != 4 && lanes != 5)) return;
            var h = new Hands(lanes);
            if (FastGap[diff] > 0)
            {
                ThinDenseRuns(notes, h, diff);
                MoveFastRepeats(notes, h, diff);
                AlternateThumbs(notes, h, diff);
            }
            FixChords(notes, h);
        }

        private static bool Single(GuitarNoteOut n) => BitOperations.PopCount(n.Mask) == 1;
        private static int LaneOf(byte bit) => BitOperations.TrailingZeroCount(bit) + 1;
        private static byte Bit(int lane) => (byte)(1 << (lane - 1));

        private static void SetMask(GuitarNoteOut n, byte mask)
        {
            if (n.Mask == mask) return;
            long end = 0, endTick = 0;
            foreach (var s in n.Sustains) if (s.EndMicros > end) { end = s.EndMicros; endTick = s.EndTick; }
            n.Mask = mask;
            n.Sustains.Clear();
            if (end > 0)
                for (int b = 0; b < 8; b++)
                    if ((mask & (1 << b)) != 0) n.Sustains.Add(new SustainOut { Mask = (byte)(1 << b), EndTick = endTick, EndMicros = end });
        }

        /// Notes of an oscillation (one thumb, then the other) are at least this far apart; each thumb gets twice this.
        private static readonly long[] OscillationGap = { 0, 160_000, 130_000, 110_000 };

        /// Pass 1: dense runs. The technique rotates through the song so it doesn't get monotonous:
        /// spaced chords for both thumbs (lane 1 + last lane), then oscillation between the outer lanes,
        /// then oscillation between the inner lanes of each thumb.
        private static void ThinDenseRuns(List<GuitarNoteOut> notes, Hands h, int diff)
        {
            var keep = new List<GuitarNoteOut>(notes.Count);
            int i = 0, run = 0;
            while (i < notes.Count)
            {
                int j = i;
                while (j + 1 < notes.Count && notes[j + 1].Micros - notes[j].Micros < DenseGap[diff]) j++;
                if (j - i + 1 < DenseRunMin) { keep.Add(notes[i]); i++; continue; }
                int technique = run++ % 3;
                long minGap = technique == 0 ? ThinnedGap[diff] : OscillationGap[diff];
                int a = technique == 1 ? 1 : 2, b = technique == 1 ? h.Lanes : h.Lanes - 1; // the two lanes to swing between
                long last = long.MinValue;
                int step = 0;
                for (int k = i; k <= j; k++)
                {
                    var n = notes[k];
                    if (n.Micros - last < minGap) continue;
                    last = n.Micros;
                    n.Sustains.Clear();
                    SetMask(n, technique == 0 ? (byte)(1 | Bit(h.Lanes)) : Bit(step++ % 2 == 0 ? a : b));
                    keep.Add(n);
                }
                i = j + 1;
            }
            notes.Clear();
            notes.AddRange(keep);
        }

        /// The lane on the other thumb that a lane swings with.
        private static int Partner(int lane, Hands h) => h.Lanes == 5
            ? lane switch { 1 => 4, 2 => 4, 3 => 1, 4 => 2, _ => 2 }
            : lane switch { 1 => 3, 2 => 4, 3 => 1, _ => 2 };

        /// Pass 2: three or more fast notes on one lane. Techniques rotate: both thumbs taking turns on yellow
        /// (4 lanes: the two middle lanes), swinging between the note and its partner on the other thumb, or swinging
        /// across the whole pad (first and last lane).
        private static void MoveFastRepeats(List<GuitarNoteOut> notes, Hands h, int diff)
        {
            int i = 0, run = 0;
            while (i < notes.Count)
            {
                int j = i;
                while (j + 1 < notes.Count && Single(notes[j]) && notes[j + 1].Mask == notes[i].Mask
                       && notes[j + 1].Micros - notes[j].Micros < FastGap[diff]) j++;
                if (Single(notes[i]) && j - i + 1 >= RepeatRunMin)
                {
                    int technique = run++ % 3;
                    int lane = LaneOf(notes[i].Mask);
                    bool onShared = (notes[i].Mask & h.Shared) != 0;
                    if (!(technique == 0 && onShared))
                        for (int k = i; k <= j; k++)
                        {
                            bool even = (k - i) % 2 == 0;
                            byte to = technique switch
                            {
                                0 => h.Shared != 0 ? h.Shared : Bit(even ? 2 : 3),
                                1 => Bit(even ? lane : Partner(lane, h)),
                                _ => Bit(even ? 1 : h.Lanes),
                            };
                            SetMask(notes[k], to);
                        }
                }
                i = j + 1;
            }
        }

        /// Pass 3: in fast passages every single note goes to the thumb that did not play the previous one.
        private static void AlternateThumbs(List<GuitarNoteOut> notes, Hands h, int diff)
        {
            Thumb prev = Thumb.None;
            int prevLane = 0, prevOrigLane = 0;
            for (int i = 0; i < notes.Count; i++)
            {
                var n = notes[i];
                bool fast = i > 0 && n.Micros - notes[i - 1].Micros < FastGap[diff];
                if (!Single(n))
                {
                    prev = Thumb.Both; prevLane = 0; prevOrigLane = 0;
                    continue;
                }
                int origLane = LaneOf(n.Mask);
                Thumb need = !fast || prev == Thumb.None || prev == Thumb.Both ? Thumb.None
                           : prev == Thumb.Left ? Thumb.Right : Thumb.Left;
                int lane = origLane;
                if (need != Thumb.None && (h.Reach(need) & n.Mask) == 0)
                    lane = Closest(h.Reach(need), h.Shared, origLane, prevLane, Math.Sign(origLane - prevOrigLane));
                if (lane != origLane) SetMask(n, Bit(lane));

                Thumb natural = h.Natural(Bit(lane));
                prev = natural != Thumb.Both ? natural
                     : need != Thumb.None ? need
                     : prev == Thumb.Left ? Thumb.Right : Thumb.Left; // yellow: the free thumb takes it
                prevLane = lane; prevOrigLane = origLane;
            }
        }

        /// The lane in reach closest to the wanted one, keeping the guitar line's direction from the previous lane.
        private static int Closest(byte reach, byte shared, int wanted, int prevLane, int direction)
        {
            int best = 0, bestScore = int.MaxValue;
            for (int lane = 1; lane <= 5; lane++)
            {
                if ((reach & Bit(lane)) == 0) continue;
                int score = Math.Abs(lane - wanted) * 2;
                // Repeating the previous lane hides the melody, except on yellow, where the other thumb takes its turn
                // (cheaper than going the wrong way).
                if (lane == prevLane) score += (shared & Bit(lane)) != 0 ? 3 : 10;
                else if (direction != 0 && Math.Sign(lane - prevLane) != direction) score += 5;
                if (score < bestScore) { bestScore = score; best = lane; }
            }
            return best;
        }

        /// Chords of two lanes of one thumb keep their outer lane and move the inner one to the other thumb.
        private static void FixChords(List<GuitarNoteOut> notes, Hands h)
        {
            foreach (var n in notes)
            {
                if (BitOperations.PopCount(n.Mask) != 2) continue;
                byte lo = (byte)(n.Mask & -n.Mask), hi = (byte)(n.Mask & ~lo);
                if (h.Splits(lo, hi)) continue;
                int l = LaneOf(lo), u = LaneOf(hi);
                bool leftSide = (hi & h.Left) != 0; // both lanes on the left thumb's side
                if (leftSide)
                {
                    for (int t = u + 1; t <= h.Lanes; t++) if (h.Splits(lo, Bit(t))) { SetMask(n, (byte)(lo | Bit(t))); break; }
                }
                else
                {
                    for (int t = l - 1; t >= 1; t--) if (h.Splits(Bit(t), hi)) { SetMask(n, (byte)(Bit(t) | hi)); break; }
                }
            }
        }
    }
}
