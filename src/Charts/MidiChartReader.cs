using System;
using System.Collections.Generic;
using System.Linq;

namespace StageTourEnhanced.Charts
{
    public static class MidiChartReader
    {
        private static readonly int[] DiffBase = { 60, 72, 84, 96 };
        private const int SoloNote = 103, TapNote = 104, StarPowerNote = 116;
        private const int TomYellow = 110, TomBlue = 111, TomGreen = 112;
        private const int FillFirst = 120, FillLast = 124;

        public static ChartData Read(byte[] bytes, SongIni ini)
        {
            var mf = MidiFile.Read(bytes);
            var data = new ChartData { SourceFormat = "mid", Resolution = mf.TicksPerQuarter };
            int multiplierNote = ini?.GetInt("multiplier_note", StarPowerNote) ?? StarPowerNote;
            if (multiplierNote != 103 && multiplierNote != 116) multiplierNote = StarPowerNote;

            foreach (var t in mf.Tracks)
            {
                foreach (var tp in t.Tempos) data.Tempos.Add(new TempoEvent { Tick = tp.Tick, MicrosPerQuarter = tp.MicrosPerQuarter });
                foreach (var ts in t.TimeSigs) data.TimeSigs.Add(new TimeSigEvent { Tick = ts.Tick, Numerator = ts.Numerator, DenominatorPow = ts.DenominatorPow });
            }

            foreach (var t in mf.Tracks)
            {
                string name = t.Name.Trim().ToUpperInvariant();
                switch (name)
                {
                    case "EVENTS": ReadEvents(data, t); break;
                    case "PART GUITAR": case "T1 GEMS": ReadFrets(data, t, Part.Guitar, multiplierNote); break;
                    case "PART BASS": ReadFrets(data, t, Part.Bass, multiplierNote); break;
                    case "PART RHYTHM": ReadFrets(data, t, Part.Rhythm, multiplierNote); break;
                    case "PART ARCADE": ReadFrets(data, t, Part.Arcade, multiplierNote); break;
                    case "PART KEYS": ReadFrets(data, t, Part.Keys, multiplierNote); break;
                    case "PART DRUMS": case "PART DRUM": ReadDrums(data, t, ini, multiplierNote); break;
                    case "PART VOCALS": ReadVocals(data.Vocals[0], t); break;
                    case "HARM1": case "PART HARM1": ReadVocals(data.Vocals[1], t); break;
                    case "HARM2": case "PART HARM2": ReadVocals(data.Vocals[2], t); break;
                    case "HARM3": case "PART HARM3": ReadVocals(data.Vocals[3], t); break;
                }
            }

            data.Normalise();
            return data;
        }

        private static void ReadEvents(ChartData data, MidiTrack t)
        {
            foreach (var tx in t.Texts)
            {
                var s = tx.Text.Trim().Trim('[', ']');
                if (s.StartsWith("section ")) data.Sections.Add(new TextEvent { Tick = tx.Tick, Text = s.Substring(8) });
                else if (s.StartsWith("prc_")) data.Sections.Add(new TextEvent { Tick = tx.Tick, Text = s.Substring(4) });
                else data.GlobalEvents.Add(new TextEvent { Tick = tx.Tick, Text = s });
            }
        }

        private static void ReadVocals(VocalTrackRaw v, MidiTrack t)
        {
            foreach (var n in t.Notes)
            {
                if (n.Note >= 36 && n.Note <= 84) v.Notes.Add(new RawVocalNote { Tick = n.Tick, Length = Math.Max(1, n.Length), Pitch = n.Note });
                else if (n.Note == 105 || n.Note == 106) { if (!v.Phrases.Any(p => p.Tick == n.Tick)) v.Phrases.Add(new Phrase { Tick = n.Tick, Length = n.Length }); }
                else if (n.Note == StarPowerNote) v.StarPower.Add(new Phrase { Tick = n.Tick, Length = n.Length });
                else if (n.Note == 96) v.PlayablePercussion.Add(n.Tick);
                else if (n.Note == 97) v.SoundPercussion.Add(n.Tick);
                else if (n.Note == 0) v.RangeShifts.Add(new Phrase { Tick = n.Tick, Length = n.Length });
                else if (n.Note == 1) v.LyricShifts.Add(n.Tick);
            }
            foreach (var tx in t.Texts)
            {
                if (tx.Type != 5 && tx.Type != 1) continue;
                var s = tx.Text;
                if (s.StartsWith("[") || s.Length == 0) continue;
                v.Lyrics.Add(new TextEvent { Tick = tx.Tick, Text = s });
            }
        }

        private static void ReadFrets(ChartData data, MidiTrack t, Part part, int multiplierNote)
        {
            bool enhancedOpens = t.Texts.Any(x => x.Text.Contains("ENHANCED_OPENS"));
            var sp = data.List(data.StarPower, part);
            var solos = data.List(data.Solos, part);

            foreach (var n in t.Notes)
            {
                if (n.Note == multiplierNote) { sp.Add(new Phrase { Tick = n.Tick, Length = n.Length }); continue; }
                if (n.Note == SoloNote && multiplierNote != SoloNote) { solos.Add(new Phrase { Tick = n.Tick, Length = n.Length }); continue; }
                if (n.Note == TapNote)
                {
                    for (int d = 0; d < 4; d++) data.Fret(part, (Diff)d).Tap.Add(new Phrase { Tick = n.Tick, Length = n.Length });
                    continue;
                }

                for (int d = 0; d < 4; d++)
                {
                    int rel = n.Note - DiffBase[d];
                    if (rel < -1 || rel > 6) continue;
                    var track = data.Fret(part, (Diff)d);
                    if (rel == -1) { if (enhancedOpens) track.Notes.Add(new RawFret { Tick = n.Tick, Lane = 0, Length = n.Length }); }
                    else if (rel <= 4) track.Notes.Add(new RawFret { Tick = n.Tick, Lane = rel + 1, Length = n.Length });
                    else if (rel == 5) track.ForceHopo.Add(new Phrase { Tick = n.Tick, Length = Math.Max(1, n.Length) });
                    else if (rel == 6) track.ForceStrum.Add(new Phrase { Tick = n.Tick, Length = Math.Max(1, n.Length) });
                }
            }

            var openStart = new Dictionary<(int diff, int type), long>();
            foreach (var sx in t.Sysex)
            {
                var d = sx.Data;
                if (d.Length < 7 || d[0] != 0x50 || d[1] != 0x53 || d[2] != 0x00 || d[3] != 0x00) continue;
                int diff = d[4], type = d[5]; bool on = d[6] != 0;
                if (type != 1 && type != 4) continue;
                if (on) { openStart[(diff, type)] = sx.Tick; continue; }
                if (!openStart.TryGetValue((diff, type), out var st)) continue;
                openStart.Remove((diff, type));
                var phrase = new Phrase { Tick = st, Length = Math.Max(1, sx.Tick - st) };
                for (int di = 0; di < 4; di++)
                {
                    if (diff != 0xFF && diff != di) continue;
                    var track = data.Fret(part, (Diff)di);
                    if (type == 4) track.Tap.Add(phrase); else track.OpenPhrases.Add(phrase);
                }
            }
        }

        private static void ReadDrums(ChartData data, MidiTrack t, SongIni ini, int multiplierNote)
        {
            var sp = data.List(data.StarPower, Part.Drums);
            var solos = data.List(data.Solos, Part.Drums);
            bool dynamics = t.Texts.Any(x => x.Text.Contains("ENABLE_CHART_DYNAMICS"));
            data.ProDrums = ini?.GetBool("pro_drums", false) ?? false;
            bool fiveLane = ini?.GetBool("five_lane_drums", false) ?? false;

            foreach (var n in t.Notes)
            {
                if (n.Note == multiplierNote) { sp.Add(new Phrase { Tick = n.Tick, Length = n.Length }); continue; }
                if (n.Note == SoloNote && multiplierNote != SoloNote) { solos.Add(new Phrase { Tick = n.Tick, Length = n.Length }); continue; }
                if (n.Note >= FillFirst && n.Note <= FillLast)
                {
                    if (!data.DrumFills.Any(f => f.Tick == n.Tick)) data.DrumFills.Add(new Phrase { Tick = n.Tick, Length = n.Length });
                    continue;
                }
                if (n.Note == TomYellow || n.Note == TomBlue || n.Note == TomGreen)
                {
                    for (int d = 0; d < 4; d++) data.Drum((Diff)d).TomMarkers[n.Note - TomYellow].Add(new Phrase { Tick = n.Tick, Length = n.Length });
                    continue;
                }
                if (n.Note == 109)
                {
                    for (int d = 0; d < 4; d++) data.Drum((Diff)d).Flams.Add(new Phrase { Tick = n.Tick, Length = Math.Max(1, n.Length) });
                    continue;
                }
                if (n.Note == 95)
                {
                    data.Drum(Diff.Expert).DoubleKick.Add(n.Tick);
                    continue;
                }
                for (int d = 0; d < 4; d++)
                {
                    int rel = n.Note - DiffBase[d];
                    if (rel < 0 || rel > 5) continue;
                    if (rel == 5) fiveLane = true;
                    var track = data.Drum((Diff)d);
                    track.Notes.Add(new RawDrum { Tick = n.Tick, Lane = rel, Velocity = n.Velocity });
                    if (dynamics && rel > 0)
                    {
                        if (n.Velocity == 127) track.Accents.Add((n.Tick, rel));
                        else if (n.Velocity == 1) track.Ghosts.Add((n.Tick, rel));
                    }
                }
            }
            data.FiveLaneDrums = fiveLane;
        }
    }
}
