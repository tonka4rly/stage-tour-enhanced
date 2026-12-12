using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

namespace StageTourEnhanced.Charts
{
    /// Builds the source of the arcade charts from whichever instrument is the most fun to play in each part of the
    /// song, instead of always the lead guitar: the vocal melody in a verse where the guitar only strums, the drums
    /// in a fill, the keys in a piano break. The result is a five-fret chart (same masks as a guitar part), which
    /// PadConverter and ArcadeRechart then turn into 4-lane and 5-lane pad charts; the game's difficulty ratings are
    /// computed from those pad charts, so they follow the mix.
    ///
    /// The song is cut into windows of up to four bars that restart at every section marker. Each candidate gets a score per window from its Expert notes:
    /// note density near a comfortable pad speed, how much the line moves between lanes, rhythmic variety, plus a
    /// bonus where the part is featured (guitar solo, drum fill, sung melody), all scaled by how much of the window the
    /// part actually covers. The best one wins, with hysteresis and fatigue so the source changes when another part is
    /// clearly better or the current one has had a long turn. Pauses of 1.5 s or more left in the result while
    /// another part plays are filled from that part, so the player is never idle while the band plays.
    public static class ArcadeMix
    {
        /// Set from the plugin's config; off by default.
        public static bool Enabled = false;

        /// Which parts the mix may use, indexed by Source; set from the plugin's config (all on by default).
        public static readonly bool[] Allowed = { true, true, true, true, true, true };
        /// Allowed parts as bits (Source order), for the song cache version.
        public static int AllowedMask { get { int m = 0; for (int i = 0; i < Allowed.Length; i++) if (Allowed[i]) m |= 1 << i; return m; } }
        private static bool AllAllowed => Array.TrueForAll(Allowed, a => a);

        private const int BarsPerWindow = 4;
        /// A section marker only starts a new window if the current one has at least this many bars (no 1-bar flips).
        private const int MinWindowBars = 2;
        /// Notes of the mix closer than this (where one part hands over to another) are merged into the first (µs).
        private const long MinNoteGap = 70_000;
        /// Notes per second where a pad chart feels best (official Expert pad charts: 3.5-5.8); the score falls off on both sides.
        private const double SweetSpotNps = 4.5, SweetSpotWidth = 2.5;
        /// A new source must beat the current one by this factor (plus a small constant) to take over.
        private const double SwitchFactor = 1.25, SwitchMargin = 0.05;
        /// A pause this long in the arcade chart while another part is playing counts as idle and gets filled (µs).
        private const long IdleGap = 1_500_000;
        /// After this many windows on one source it starts to tire, so other parts get their moment.
        private const int FreshWindows = 3;
        private const double FatiguePerWindow = 0.06;
        /// Lower difficulties made by thinning a part that has no chart of its own for them (µs; Easy..Expert).
        private static readonly long[] ReduceGap = { 450_000, 300_000, 200_000, 0 };

        private const byte Open = 1, Green = 2, Red = 4, Yellow = 8, Blue = 16, Orange = 32;

        public enum Source { Guitar, Rhythm, Bass, Keys, Drums, Vocals }

        private sealed class Candidate
        {
            public Source Source;
            public readonly List<GuitarNoteOut>[] Diffs = { null, null, null, null }; // null: made from Expert
            public List<RangeOut> Featured = new(); // where the part has the spotlight
        }

        /// The mixed five-fret part, or null when there is nothing to mix (one candidate or none).
        /// plan describes the choice per section for the log.
        public static FretPartOut Build(ChartData data, TempoMap tempo,
            Func<FretTrackRaw, List<GuitarNoteOut>> processFrets, out string plan)
        {
            plan = null;
            var cands = new List<Candidate>();
            void AddFrets(Source s, Part p)
            {
                if (!Allowed[(int)s]) return;
                var c = new Candidate { Source = s };
                for (int d = 0; d < 4; d++)
                    if (data.Frets.TryGetValue((p, (Diff)d), out var raw) && !raw.IsEmpty) c.Diffs[d] = processFrets(raw);
                if (c.Diffs[3] == null || c.Diffs[3].Count == 0) return;
                if (data.Solos.TryGetValue(p, out var solos))
                    c.Featured.AddRange(solos.Select(x => new RangeOut { StartMicros = tempo.ToMicros(x.Tick), EndMicros = tempo.ToMicros(x.EndTick) }));
                cands.Add(c);
            }
            AddFrets(Source.Guitar, Part.Guitar);
            AddFrets(Source.Rhythm, Part.Rhythm);
            AddFrets(Source.Bass, Part.Bass);
            AddFrets(Source.Keys, Part.Keys);
            var drums = DrumCandidate(data, tempo);
            if (drums != null && Allowed[(int)Source.Drums]) cands.Add(drums);
            var vocals = VocalCandidate(data, tempo);
            if (vocals != null && Allowed[(int)Source.Vocals]) cands.Add(vocals);
            // Nothing allowed is in this song: the arcade charts come from the guitar as usual. A single allowed part
            // is used on its own only when the player narrowed the choice (with every part allowed it's just the guitar).
            if (cands.Count == 0 || (cands.Count == 1 && AllAllowed)) return null;

            var windows = Windows(data, tempo, cands);
            if (windows.Count == 0) return null;

            // Choose a source per window.
            var choice = new Candidate[windows.Count];
            Candidate cur = null;
            int held = 0;
            for (int w = 0; w < windows.Count; w++)
            {
                var (ws, we) = windows[w];
                Candidate best = null; double bestScore = -1, curScore = 0;
                foreach (var c in cands)
                {
                    double s = Score(c, ws, we);
                    if (c == cur) curScore = s;
                    if (s > bestScore) { bestScore = s; best = c; }
                }
                curScore -= FatiguePerWindow * Math.Max(0, held - FreshWindows);
                if (cur == null || curScore < 0.02 || bestScore > curScore * SwitchFactor + SwitchMargin)
                {
                    if (best == cur) held++; else { cur = best; held = 1; }
                }
                else held++;
                choice[w] = cur;
            }

            var outp = new FretPartOut();
            for (int d = 0; d < 4; d++)
            {
                var list = outp.Diffs[d];
                for (int w = 0; w < windows.Count; w++)
                {
                    var (ws, we) = windows[w];
                    if (w == 0) ws = long.MinValue;                 // notes before the first bar
                    if (w == windows.Count - 1) we = long.MaxValue; // and after the last one
                    var c = choice[w];
                    var notes = c.Diffs[d] ?? Reduce(c.Diffs[3], d);
                    foreach (var n in notes)
                        if (n.Micros >= ws && n.Micros < we) list.Add(Copy(n));
                }
            }
            if (outp.IsEmpty) return null;
            int filled = FillIdle(outp, cands);
            foreach (var list in outp.Diffs) DropCrowded(list);

            // Star Power: the lead guitar's phrases, else any part's.
            foreach (var p in new[] { Part.Guitar, Part.Rhythm, Part.Bass, Part.Drums, Part.Vocals })
                if (data.StarPower.TryGetValue(p, out var sp) && sp.Count > 0)
                {
                    outp.StarPower.AddRange(sp.Select(x => new RangeOut { StartMicros = tempo.ToMicros(x.Tick), EndMicros = tempo.ToMicros(x.EndTick) }));
                    break;
                }
            if (outp.StarPower.Count == 0 && data.Vocals[0].StarPower.Count > 0)
                outp.StarPower.AddRange(data.Vocals[0].StarPower.Select(x => new RangeOut { StartMicros = tempo.ToMicros(x.Tick), EndMicros = tempo.ToMicros(x.EndTick) }));

            var sb = new StringBuilder();
            Source? last = null;
            for (int w = 0; w < windows.Count; w++)
            {
                if (choice[w].Source == last) continue;
                last = choice[w].Source;
                long s = windows[w].start / 1_000_000;
                sb.Append(sb.Length > 0 ? ", " : "").Append($"{s / 60}:{s % 60:00} {last}");
            }
            if (filled > 0) sb.Append($" (+{filled} pauses filled)");
            plan = sb.ToString();
            return outp;
        }

        /// At a hand-over two parts can play almost together; keep the first note of anything closer than MinNoteGap.
        private static void DropCrowded(List<GuitarNoteOut> list)
        {
            var keep = new List<GuitarNoteOut>(list.Count);
            foreach (var n in list)
                if (keep.Count == 0 || n.Micros - keep[^1].Micros >= MinNoteGap) keep.Add(n);
            list.Clear();
            list.AddRange(keep);
        }

        /// Where the mixed chart pauses for IdleGap or more while another part plays, that part fills the pause
        /// (the one with the most notes there), on every difficulty. Returns how many pauses were filled.
        private static int FillIdle(FretPartOut outp, List<Candidate> cands)
        {
            var expert = outp.Diffs[3];
            if (expert.Count == 0) return 0;
            var pauses = new List<(long from, long to)>();
            long prevEnd = 0;
            foreach (var n in expert)
            {
                if (n.Micros - prevEnd >= IdleGap) pauses.Add((prevEnd, n.Micros));
                prevEnd = Math.Max(prevEnd, End(n));
            }
            long songEnd = cands.Max(c => c.Diffs[3].Count > 0 ? End(c.Diffs[3][^1]) : 0);
            if (songEnd - prevEnd >= IdleGap) pauses.Add((prevEnd, songEnd + 1));

            const long Margin = 150_000; // keep clear of the notes around the pause
            int filled = 0;
            foreach (var (from, to) in pauses)
            {
                long a = from + Margin, b = to - Margin;
                Candidate best = null; int bestCount = 1;
                foreach (var c in cands)
                {
                    int count = LowerBound(c.Diffs[3], b) - LowerBound(c.Diffs[3], a);
                    if (count > bestCount) { bestCount = count; best = c; }
                }
                if (best == null) continue;
                filled++;
                for (int d = 0; d < 4; d++)
                {
                    var notes = best.Diffs[d] ?? Reduce(best.Diffs[3], d);
                    foreach (var n in notes)
                        if (n.Micros >= a && n.Micros < b)
                        {
                            var o = Copy(n);
                            // A sustain must not run into the note after the pause.
                            for (int k = 0; k < o.Sustains.Count; k++)
                                if (o.Sustains[k].EndMicros > b) { var su = o.Sustains[k]; su.EndMicros = b; o.Sustains[k] = su; }
                            outp.Diffs[d].Add(o);
                        }
                }
            }
            if (filled > 0) foreach (var list in outp.Diffs) list.Sort((x, y) => x.Micros.CompareTo(y.Micros));
            return filled;
        }

        private static GuitarNoteOut Copy(GuitarNoteOut n)
        {
            var o = new GuitarNoteOut { Tick = n.Tick, Micros = n.Micros, Mask = n.Mask, Style = n.Style };
            o.Sustains.AddRange(n.Sustains);
            return o;
        }

        /// Score of a candidate in one window, from its Expert notes.
        private static double Score(Candidate c, long ws, long we)
        {
            var notes = c.Diffs[3];
            int lo = LowerBound(notes, ws), hi = LowerBound(notes, we);
            int n = hi - lo;
            if (n < 3) return 0;
            double secs = Math.Max(0.5, (we - ws) / 1e6);
            double nps = n / secs;
            double density = Math.Exp(-Math.Pow((nps - SweetSpotNps) / SweetSpotWidth, 2));

            int changes = 0;
            var masks = new HashSet<byte>();
            var gaps = new HashSet<long>();
            for (int i = lo; i < hi; i++)
            {
                masks.Add(notes[i].Mask);
                if (i > lo)
                {
                    if (notes[i].Mask != notes[i - 1].Mask) changes++;
                    gaps.Add((notes[i].Micros - notes[i - 1].Micros) / 30_000); // 30 ms buckets
                }
            }
            double variety = 0.5 * changes / Math.Max(1, n - 1) + 0.5 * Math.Min(1, masks.Count / 4.0);
            double rhythm = Math.Min(1, (gaps.Count - 1) / 3.0);
            double score = density * (0.4 + 0.6 * variety) * (0.7 + 0.3 * rhythm);

            // Coverage: a part that stops for a while inside the window (a singer between lines, a guitar resting)
            // would leave the player idle, so its score shrinks with the silent share of the window.
            long idle = 0, prevEnd = ws;
            for (int i = lo; i < hi; i++)
            {
                long gap = notes[i].Micros - prevEnd;
                if (gap > IdleGap / 2) idle += gap;
                prevEnd = Math.Max(prevEnd, End(notes[i]));
            }
            if (we - prevEnd > IdleGap / 2) idle += we - prevEnd;
            double coverage = Math.Clamp(1 - idle / (double)Math.Max(1, we - ws), 0, 1);

            bool featured = c.Featured.Any(r => r.StartMicros < we && r.EndMicros > ws);
            score += c.Source switch
            {
                Source.Guitar => featured ? 0.25 : 0.05,   // the default: a slight edge, more in solos
                Source.Drums => featured ? 0.2 : -0.05,    // fills are fun, plain grooves less so
                Source.Vocals => 0.1,                       // the melody everyone knows
                Source.Bass => -0.1,
                _ => featured ? 0.15 : 0,
            };
            return Math.Max(0, score * Math.Pow(coverage, 1.5));
        }

        private static long End(GuitarNoteOut n)
        {
            long e = n.Micros;
            foreach (var s in n.Sustains) e = Math.Max(e, s.EndMicros);
            return e;
        }

        private static int LowerBound(List<GuitarNoteOut> notes, long micros)
        {
            int a = 0, b = notes.Count;
            while (a < b) { int m = (a + b) / 2; if (notes[m].Micros < micros) a = m + 1; else b = m; }
            return a;
        }

        /// Windows of BarsPerWindow bars (time signatures respected), from the first to the last candidate note.
        private static List<(long start, long end)> Windows(ChartData data, TempoMap tempo, List<Candidate> cands)
        {
            long lastTick = 0;
            foreach (var c in cands) foreach (var n in c.Diffs[3]) lastTick = Math.Max(lastTick, n.Tick);
            var bars = new List<long>();
            var sigs = data.TimeSigs;
            long tick = 0;
            int si = 0;
            while (tick <= lastTick && bars.Count < 100_000)
            {
                while (si + 1 < sigs.Count && sigs[si + 1].Tick <= tick) si++;
                bars.Add(tick);
                var ts = sigs.Count > 0 ? sigs[si] : new TimeSigEvent { Numerator = 4, DenominatorPow = 2 };
                long barTicks = Math.Max(1, (long)data.Resolution * 4 * Math.Max(1, ts.Numerator) >> Math.Max(0, ts.DenominatorPow));
                tick += barTicks;
            }
            bars.Add(tick);
            // A window starts at every section marker (verse, chorus, solo...), so the source changes where the song
            // does; between markers, windows are BarsPerWindow bars long.
            var sectionBars = new HashSet<int>();
            foreach (var sec in data.Sections)
            {
                int b = bars.BinarySearch(sec.Tick);
                if (b < 0) b = ~b - 1; // the bar the marker falls in
                if (b > 0) sectionBars.Add(b);
            }
            var result = new List<(long, long)>();
            int start = 0;
            for (int i = 1; i < bars.Count; i++)
            {
                bool cutHere = i - start >= BarsPerWindow || (sectionBars.Contains(i) && i - start >= MinWindowBars);
                if (!cutHere && i != bars.Count - 1) continue;
                result.Add((tempo.ToMicros(bars[start]), tempo.ToMicros(bars[i])));
                start = i;
            }
            return result;
        }

        /// Lower difficulty from Expert notes: drop notes closer than the difficulty's gap; Easy plays single notes.
        private static List<GuitarNoteOut> Reduce(List<GuitarNoteOut> expert, int d)
        {
            if (d == 3) return expert;
            var outp = new List<GuitarNoteOut>();
            long last = long.MinValue / 2;
            foreach (var n in expert)
            {
                if (n.Micros - last < ReduceGap[d]) continue;
                last = n.Micros;
                var c = Copy(n);
                if (d == 0 && BitOperations.PopCount(c.Mask) > 1)
                {
                    byte low = (byte)(c.Mask & -c.Mask);
                    c.Mask = low;
                    for (int k = 0; k < c.Sustains.Count; k++) { var s = c.Sustains[k]; s.Mask = low; c.Sustains[k] = s; }
                    if (c.Sustains.Count > 1) c.Sustains.RemoveRange(1, c.Sustains.Count - 1);
                }
                outp.Add(c);
            }
            return outp;
        }

        /// Drums as a five-fret line: kick on green and snare on blue, so a groove swings between the thumbs;
        /// hi-hat/yellow on yellow, blue on red, green on orange. At most two hits at once, by importance.
        private static Candidate DrumCandidate(ChartData data, TempoMap tempo)
        {
            var c = new Candidate { Source = Source.Drums };
            for (int d = 0; d < 4; d++)
            {
                if (!data.Drums.TryGetValue((Diff)d, out var raw) || raw.IsEmpty) continue;
                var list = new List<GuitarNoteOut>();
                foreach (var g in raw.Notes.GroupBy(x => x.Tick).OrderBy(g => g.Key))
                {
                    var lanes = g.Select(x => x.Lane).Distinct().OrderBy(Priority).Take(2);
                    byte mask = 0;
                    foreach (var l in lanes) mask |= l switch { 0 => Green, 1 => Blue, 2 => Yellow, 3 => Red, _ => Orange };
                    if (mask == 0) continue;
                    list.Add(new GuitarNoteOut { Tick = g.Key, Micros = tempo.ToMicros(g.Key), Mask = mask });
                }
                if (list.Count > 0) c.Diffs[d] = list;
            }
            if (c.Diffs[3] == null) return null;
            c.Featured.AddRange(data.DrumFills.Select(x => new RangeOut { StartMicros = tempo.ToMicros(x.Tick), EndMicros = tempo.ToMicros(x.EndTick) }));
            return c;

            static int Priority(int lane) => lane switch { 1 => 0, 0 => 1, 3 => 2, 4 => 3, 5 => 4, _ => 5 };
        }

        /// The lead vocal melody as a five-fret line: within each phrase the pitch range is spread over the five lanes
        /// (a narrow phrase stays around yellow); held notes become sustains. Talkies and slides are left out.
        private static Candidate VocalCandidate(ChartData data, TempoMap tempo)
        {
            var raw = data.Vocals[0];
            if (raw.Notes.Count < 8) return null;
            var lyricAt = new Dictionary<long, string>();
            foreach (var l in raw.Lyrics) lyricAt[l.Tick] = l.Text;
            var sung = raw.Notes.Where(n =>
            {
                lyricAt.TryGetValue(n.Tick, out var lyr); lyr ??= "";
                return !lyr.Contains('#') && !lyr.Contains('^') && !lyr.StartsWith("+");
            }).ToList();
            if (sung.Count < 8) return null;

            var phrases = raw.Phrases.Count > 0 ? raw.Phrases : new List<Phrase> { new Phrase { Tick = 0, Length = long.MaxValue / 4 } };
            var list = new List<GuitarNoteOut>();
            long minSustainTicks = data.Resolution / 2;
            foreach (var ph in phrases)
            {
                var notes = sung.Where(n => n.Tick >= ph.Tick && n.Tick < ph.EndTick).ToList();
                if (notes.Count == 0) continue;
                int lo = notes.Min(n => n.Pitch), hi = notes.Max(n => n.Pitch);
                double mid = (lo + hi) / 2.0;
                int prevPitch = -1, repeat = 0;
                foreach (var n in notes)
                {
                    int lane = hi - lo >= 5
                        ? (int)Math.Round((n.Pitch - lo) * 4.0 / (hi - lo))
                        : Math.Clamp(2 + (int)Math.Round(n.Pitch - mid), 0, 4);
                    // The same pitch sung again and again would sit on one lane: every other repeat moves to the
                    // other thumb's side, so it reads as a pulse instead of a wall of one colour.
                    repeat = n.Pitch == prevPitch ? repeat + 1 : 0;
                    prevPitch = n.Pitch;
                    if (repeat % 2 == 1) lane = lane < 2 ? lane + 2 : lane == 2 ? 3 : lane - 2;
                    byte mask = (byte)(Green << lane);
                    var o = new GuitarNoteOut { Tick = n.Tick, Micros = tempo.ToMicros(n.Tick), Mask = mask };
                    if (n.Length >= minSustainTicks)
                        o.Sustains.Add(new SustainOut { Mask = mask, EndTick = n.Tick + n.Length, EndMicros = tempo.ToMicros(n.Tick + n.Length) });
                    list.Add(o);
                }
            }
            list.Sort((a, b) => a.Micros.CompareTo(b.Micros));
            // Merge notes on the same tick (a phrase overlap) into one.
            for (int i = list.Count - 1; i > 0; i--) if (list[i].Tick == list[i - 1].Tick) list.RemoveAt(i);
            if (list.Count < 8) return null;
            var c = new Candidate { Source = Source.Vocals };
            c.Diffs[3] = list;
            return c;
        }
    }
}
