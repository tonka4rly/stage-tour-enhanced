using System;
using System.Collections.Generic;

namespace StageTourEnhanced.Charts
{
    /// Arcade: an optional hand-authored arcade chart (MIDI track "PART ARCADE", five-fret layout); used only as the pad source.
    /// Keys: five-fret keys ("PART KEYS" / [ExpertKeyboard]); read for the arcade, not shown as an instrument.
    public enum Part { Guitar, Bass, Rhythm, Drums, Vocals, Arcade, Keys }
    public enum Diff { Easy = 0, Medium = 1, Hard = 2, Expert = 3 }

    public struct TempoEvent { public long Tick; public long MicrosPerQuarter; }
    public struct TimeSigEvent { public long Tick; public int Numerator; public int DenominatorPow; }
    public struct Phrase { public long Tick; public long Length; public long EndTick => Tick + Length; }
    public struct TextEvent { public long Tick; public string Text; }

    public struct RawFret { public long Tick; public int Lane; public long Length; }

    public struct RawDrum { public long Tick; public int Lane; public int Velocity; }

    public sealed class FretTrackRaw
    {
        public readonly List<RawFret> Notes = new();
        public readonly HashSet<long> ForceFlip = new();
        public readonly List<Phrase> ForceHopo = new();
        public readonly List<Phrase> ForceStrum = new();
        public readonly List<Phrase> Tap = new();
        public readonly HashSet<long> TapTicks = new();
        public readonly List<Phrase> OpenPhrases = new();
        public bool IsEmpty => Notes.Count == 0;
    }

    public struct RawVocalNote { public long Tick; public long Length; public int Pitch; }

    public sealed class VocalTrackRaw
    {
        public readonly List<RawVocalNote> Notes = new();
        public readonly List<TextEvent> Lyrics = new();
        public readonly List<Phrase> Phrases = new();
        public readonly List<Phrase> StarPower = new();
        public readonly List<long> PlayablePercussion = new();
        public readonly List<long> SoundPercussion = new();
        public readonly List<Phrase> RangeShifts = new();
        public readonly List<long> LyricShifts = new();
        public bool IsEmpty => Notes.Count == 0 && Lyrics.Count == 0;
    }

    public sealed class DrumTrackRaw
    {
        public readonly List<RawDrum> Notes = new();
        public readonly HashSet<(long, int)> CymbalMarkers = new();
        public readonly List<Phrase>[] TomMarkers = { new(), new(), new() };
        public readonly HashSet<(long, int)> Accents = new();
        public readonly HashSet<(long, int)> Ghosts = new();
        public readonly HashSet<long> DoubleKick = new();
        public readonly List<Phrase> Flams = new();
        public bool IsEmpty => Notes.Count == 0;
    }

    public sealed class ChartData
    {
        public string SourceFormat;
        public int Resolution = 192;
        public readonly List<TempoEvent> Tempos = new();
        public readonly List<TimeSigEvent> TimeSigs = new();
        public readonly List<TextEvent> Sections = new();
        public readonly List<TextEvent> GlobalEvents = new();

        public readonly Dictionary<(Part, Diff), FretTrackRaw> Frets = new();
        public readonly Dictionary<Diff, DrumTrackRaw> Drums = new();
        public readonly Dictionary<Part, List<Phrase>> StarPower = new();
        public readonly Dictionary<Part, List<Phrase>> Solos = new();
        public readonly List<Phrase> DrumFills = new();

        public readonly VocalTrackRaw[] Vocals = { new(), new(), new(), new() };

        public bool FiveLaneDrums;
        public bool ProDrums;
        public double ChartOffsetSeconds;

        public FretTrackRaw Fret(Part p, Diff d)
        {
            if (!Frets.TryGetValue((p, d), out var t)) Frets[(p, d)] = t = new FretTrackRaw();
            return t;
        }

        public DrumTrackRaw Drum(Diff d)
        {
            if (!Drums.TryGetValue(d, out var t)) Drums[d] = t = new DrumTrackRaw();
            return t;
        }

        public List<Phrase> List(Dictionary<Part, List<Phrase>> map, Part p)
        {
            if (!map.TryGetValue(p, out var l)) map[p] = l = new List<Phrase>();
            return l;
        }

        public void Normalise()
        {
            Tempos.Sort((a, b) => a.Tick.CompareTo(b.Tick));
            TimeSigs.Sort((a, b) => a.Tick.CompareTo(b.Tick));
            if (Tempos.Count == 0 || Tempos[0].Tick != 0) Tempos.Insert(0, new TempoEvent { Tick = 0, MicrosPerQuarter = 500_000 });
            if (TimeSigs.Count == 0 || TimeSigs[0].Tick != 0) TimeSigs.Insert(0, new TimeSigEvent { Tick = 0, Numerator = 4, DenominatorPow = 2 });
            foreach (var t in Frets.Values) t.Notes.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Lane.CompareTo(b.Lane));
            foreach (var t in Drums.Values) t.Notes.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Lane.CompareTo(b.Lane));
            foreach (var v in Vocals) { v.Notes.Sort((a, b) => a.Tick.CompareTo(b.Tick)); v.Lyrics.Sort((a, b) => a.Tick.CompareTo(b.Tick)); v.Phrases.Sort((a, b) => a.Tick.CompareTo(b.Tick)); }
        }
    }

    public sealed class TempoMap
    {
        private readonly int _resolution;
        private readonly long[] _ticks;
        private readonly long[] _mpq;
        private readonly double[] _startMicros;

        public TempoMap(ChartData data)
        {
            _resolution = data.Resolution;

            var list = new List<TempoEvent>();
            foreach (var t in data.Tempos)
            {
                if (t.MicrosPerQuarter <= 0) continue;
                if (list.Count > 0 && list[^1].Tick == t.Tick) list[^1] = t; else list.Add(t);
            }
            _ticks = new long[list.Count]; _mpq = new long[list.Count]; _startMicros = new double[list.Count];
            double acc = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) acc += (list[i].Tick - list[i - 1].Tick) * (double)list[i - 1].MicrosPerQuarter / _resolution;
                _ticks[i] = list[i].Tick; _mpq[i] = list[i].MicrosPerQuarter; _startMicros[i] = acc;
            }
        }

        public IReadOnlyList<long> TempoTicks => _ticks;
        public long MicrosPerQuarterAt(int index) => _mpq[index];
        public long StartMicrosAt(int index) => (long)Math.Round(_startMicros[index]);

        public long ToMicros(long tick)
        {
            int i = Array.BinarySearch(_ticks, tick);
            if (i < 0) i = ~i - 1;
            if (i < 0) i = 0;
            return (long)Math.Round(_startMicros[i] + (tick - _ticks[i]) * (double)_mpq[i] / _resolution);
        }
    }
}
