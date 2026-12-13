using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using StageTourEnhanced.Charts;

// Prints how playable the arcade charts are with two thumbs, with and without the re-chart.
// A "same-thumb fast" pair is two notes closer than the fast gap that only one thumb can reach
// (5 lanes: lanes 1-2 left, 4-5 right, yellow is shared; 4 lanes: 1-2 left, 3-4 right).
static class Program
{
    static readonly string[] Diff = { "Easy", "Medium", "Hard", "Expert" };
    static readonly long[] FastGap = { 0, 200_000, 180_000, 160_000 };

    static int Main(string[] args)
    {
        if (args.Length == 0) { Console.WriteLine("usage: PadLab <song folder|.sng>..."); return 1; }
        // PADLAB_MIX=Vocals,Drums limits the arcade mix to those parts (like the Mod menu's "Mix Uses" switches).
        var only = Environment.GetEnvironmentVariable("PADLAB_MIX");
        if (only != null)
            foreach (ArcadeMix.Source s in Enum.GetValues(typeof(ArcadeMix.Source)))
                ArcadeMix.Allowed[(int)s] = only.Split(',').Any(x => x.Trim().Equals(s.ToString(), StringComparison.OrdinalIgnoreCase));
        foreach (var path in args)
        {
            CustomSong song;
            try { song = CustomSong.Open(path); }
            catch (Exception e) { Console.WriteLine($"{path}: {e.Message}"); continue; }
            Console.WriteLine($"== {song.Ini.Name}");
            foreach (var (on, mix) in new[] { (false, false), (true, false), (true, true) })
            {
                ArcadeRechart.Enabled = on;
                ArcadeMix.Enabled = mix;
                var pc = song.Load();
                if (mix) Console.WriteLine("  mix plan: " + (pc.ArcadeMixPlan ?? "(nothing to mix)"));
                var dump = Environment.GetEnvironmentVariable("PADLAB_DUMP"); // "from-to" in seconds: prints Expert 5-lane notes
                if (dump != null && pc.FivePad != null)
                {
                    var r = dump.Split('-').Select(double.Parse).ToArray();
                    var sel = pc.FivePad.Diffs[3].Where(n => n.Micros >= r[0] * 1e6 && n.Micros <= r[1] * 1e6);
                    Console.WriteLine($"  {(mix ? "mix     " : on ? "rechart " : "original")} " + string.Join(" ", sel.Select(n => Lanes(n.Mask))));
                }
                if (pc.FivePad != null) Console.WriteLine($"  {(mix ? "mix" : on ? "rechart" : "original"),-8} idle: {Idle(pc, pc.FivePad.Diffs[3])}");
                foreach (var (lanes, part) in new[] { (5, pc.FivePad), (4, pc.FourPad) })
                    for (int d = 2; d < 4; d++)
                        if (part != null && part.Diffs[d].Count > 0)
                            Console.WriteLine($"  {(mix ? "mix" : on ? "rechart" : "original"),-8} {lanes}L {Diff[d],-6} {Stats(part.Diffs[d], lanes, d)}");
            }
        }
        return 0;
    }

    static string Lanes(byte m) { var s = ""; for (int b = 0; b < 5; b++) if ((m & (1 << b)) != 0) s += "GRYBO"[b]; return s.Length > 1 ? "[" + s + "]" : s; }

    /// Gaps of 2 s or more in the pad chart (after sustains) while the band plays: at least 4 notes of any part inside.
    static string Idle(ProcessedChart pc, List<GuitarNoteOut> pad)
    {
        var src = pc.Source;
        var any = new List<long>();
        foreach (var kv in src.Frets) if (kv.Key.Item2 == StageTourEnhanced.Charts.Diff.Expert) any.AddRange(kv.Value.Notes.Select(n => pc.Tempo.ToMicros(n.Tick)));
        if (src.Drums.TryGetValue(StageTourEnhanced.Charts.Diff.Expert, out var dr)) any.AddRange(dr.Notes.Select(n => pc.Tempo.ToMicros(n.Tick)));
        any.AddRange(src.Vocals[0].Notes.Select(n => pc.Tempo.ToMicros(n.Tick)));
        any.Sort();
        int count = 0; long worst = 0, worstAt = 0;
        for (int i = 0; i + 1 < pad.Count; i++)
        {
            long end = pad[i].Micros;
            foreach (var su in pad[i].Sustains) end = Math.Max(end, su.EndMicros);
            long gap = pad[i + 1].Micros - end;
            if (gap < 2_000_000) continue;
            int inside = any.Count(t => t > end + 100_000 && t < pad[i + 1].Micros - 100_000);
            if (inside < 4) continue;
            count++;
            if (gap > worst) { worst = gap; worstAt = end; }
        }
        return count == 0 ? "none" : $"{count} gaps, worst {worst / 1e6:0.0}s at {worstAt / 60_000_000}:{worstAt / 1_000_000 % 60:00}";
    }

    public static string Stats(List<GuitarNoteOut> notes, int lanes, int d)
    {
        byte left = lanes == 5 ? (byte)7 : (byte)3, right = lanes == 5 ? (byte)28 : (byte)12;
        int Only(byte m) => (m & left & right) != 0 ? 0 : (m & left) != 0 ? 1 : 2; // 0 shared, 1 left only, 2 right only
        int badChords = 0, sameThumb = 0, repeats = 0, fast = 0;
        // Yellow use (5 lanes): chords holding yellow, share of single notes on yellow, the longest fast run of yellows,
        // and swings (fast A-B-A on two lanes of different thumbs), the official charts' other way to play fast notes.
        int chordCount = 0, yellowChords = 0, singles = 0, yellows = 0, yellowRun = 0, longestYellow = 0, swings = 0;
        long minGap = long.MaxValue;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (BitOperations.PopCount(n.Mask) == 2)
            {
                byte lo = (byte)(n.Mask & -n.Mask), hi = (byte)(n.Mask & ~lo);
                bool split = ((lo & left) != 0 && (hi & right) != 0) || ((lo & right) != 0 && (hi & left) != 0);
                if (!split) badChords++;
            }
            if (BitOperations.PopCount(n.Mask) >= 2) chordCount++;
            if (lanes == 5 && BitOperations.PopCount(n.Mask) >= 2 && (n.Mask & 4) != 0) yellowChords++;
            if (BitOperations.PopCount(n.Mask) == 1)
            {
                singles++;
                bool y = lanes == 5 && n.Mask == 4;
                if (y) yellows++;
                bool fastY = y && i > 0 && notes[i - 1].Mask == 4 && n.Micros - notes[i - 1].Micros < FastGap[d];
                yellowRun = y ? (fastY ? yellowRun + 1 : 1) : 0;
                longestYellow = Math.Max(longestYellow, yellowRun);
                if (i >= 2 && notes[i - 2].Mask == n.Mask && notes[i - 1].Mask != n.Mask && BitOperations.PopCount(notes[i - 1].Mask) == 1
                    && n.Micros - notes[i - 2].Micros < 2 * FastGap[d] && Only(n.Mask) != Only(notes[i - 1].Mask)) swings++;
            }
            if (i == 0) continue;
            var p = notes[i - 1];
            long gap = n.Micros - p.Micros;
            minGap = Math.Min(minGap, gap);
            if (gap >= FastGap[d]) continue;
            fast++;
            if (BitOperations.PopCount(n.Mask) != 1 || BitOperations.PopCount(p.Mask) != 1) continue;
            int a = Only(p.Mask), b = Only(n.Mask);
            if (a != 0 && a == b) { sameThumb++; if (p.Mask == n.Mask) repeats++; }
        }
        return $"notes={notes.Count,4} fast={fast,4} sameThumbFast={sameThumb,4} (repeats {repeats,3}) badChords={badChords,3} minGap={(minGap == long.MaxValue ? 0 : minGap / 1000),3}ms" +
               (lanes == 5 ? $" chords={chordCount,3} yellowChords={yellowChords,3} yellow={100 * yellows / Math.Max(1, singles),2}% longestYellow={longestYellow,2} swings={swings,3}" : "");
    }
}
