using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace StageTourEnhanced.Charts
{
    public static class DotChartReader
    {
        private static readonly Dictionary<string, Diff> DiffPrefixes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Easy"] = Diff.Easy, ["Medium"] = Diff.Medium, ["Hard"] = Diff.Hard, ["Expert"] = Diff.Expert,
        };

        private static readonly Dictionary<string, Part> InstrumentSuffixes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Single"] = Part.Guitar, ["DoubleBass"] = Part.Bass, ["DoubleRhythm"] = Part.Rhythm, ["Drums"] = Part.Drums, ["Keyboard"] = Part.Keys,
        };

        public static ChartData Read(byte[] bytes) => Read(Decode(bytes));

        public static string Decode(byte[] bytes) => TextDecoding.Decode(bytes);

        public static ChartData Read(string text)
        {
            var data = new ChartData { SourceFormat = "chart" };
            string section = null;
            var lines = text.Split('\n');

            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("[") && line.EndsWith("]")) { section = line.Substring(1, line.Length - 2); continue; }
                if (line == "{" || line == "}" || section == null) continue;

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();

                if (section.Equals("Song", StringComparison.OrdinalIgnoreCase)) { ReadSongLine(data, key, value); continue; }
                if (!long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out long tick)) continue;
                var parts = value.Split(new[] { ' ' }, 2);
                string type = parts[0];
                string rest = parts.Length > 1 ? parts[1].Trim() : "";

                if (section.Equals("SyncTrack", StringComparison.OrdinalIgnoreCase)) ReadSync(data, tick, type, rest);
                else if (section.Equals("Events", StringComparison.OrdinalIgnoreCase)) ReadEvent(data, tick, type, rest);
                else ReadTrackLine(data, section, tick, type, rest);
            }

            foreach (var t in data.Drums.Values)
                if (t.Notes.Exists(n => n.Lane == 5)) data.FiveLaneDrums = true;
            data.Normalise();
            return data;
        }

        private static void ReadSongLine(ChartData data, string key, string value)
        {
            if (key.Equals("Resolution", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var res) && res > 0)
                data.Resolution = res;
            else if (key.Equals("Offset", StringComparison.OrdinalIgnoreCase) &&
                     double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var off))
                data.ChartOffsetSeconds = off;
        }

        private static void ReadSync(ChartData data, long tick, string type, string rest)
        {
            var f = rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (type == "B" && f.Length >= 1 && long.TryParse(f[0], out var milliBpm) && milliBpm > 0)
                data.Tempos.Add(new TempoEvent { Tick = tick, MicrosPerQuarter = (long)Math.Round(60_000_000_000.0 / milliBpm) });
            else if (type == "TS" && f.Length >= 1 && int.TryParse(f[0], out var num))
                data.TimeSigs.Add(new TimeSigEvent { Tick = tick, Numerator = num, DenominatorPow = f.Length >= 2 && int.TryParse(f[1], out var dp) ? dp : 2 });
        }

        private static void ReadEvent(ChartData data, long tick, string type, string rest)
        {
            if (type != "E") return;
            var text = rest.Trim('"');
            if (text.StartsWith("section ")) data.Sections.Add(new TextEvent { Tick = tick, Text = text.Substring(8) });
            else if (text.StartsWith("lyric ")) data.Vocals[0].Lyrics.Add(new TextEvent { Tick = tick, Text = text.Substring(6) });
            else if (text == "phrase_start") data.Vocals[0].Phrases.Add(new Phrase { Tick = tick, Length = -1 });
            else if (text == "phrase_end")
            {
                var ph = data.Vocals[0].Phrases;
                if (ph.Count > 0 && ph[^1].Length < 0) ph[^1] = new Phrase { Tick = ph[^1].Tick, Length = Math.Max(1, tick - ph[^1].Tick) };
            }
            else data.GlobalEvents.Add(new TextEvent { Tick = tick, Text = text });
        }

        private static void ReadTrackLine(ChartData data, string section, long tick, string type, string rest)
        {
            Diff diff = default; Part part = default; bool found = false;
            foreach (var dp in DiffPrefixes)
            {
                if (!section.StartsWith(dp.Key, StringComparison.OrdinalIgnoreCase)) continue;
                var suffix = section.Substring(dp.Key.Length);
                if (InstrumentSuffixes.TryGetValue(suffix, out part)) { diff = dp.Value; found = true; }
                break;
            }
            if (!found) return;

            var f = rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            long A(int i) => f.Length > i && long.TryParse(f[i], out var v) ? v : 0;

            switch (type)
            {
                case "N":
                    if (part == Part.Drums) ReadDrumNote(data.Drum(diff), tick, (int)A(0));
                    else ReadFretNote(data.Fret(part, diff), tick, (int)A(0), A(1));
                    break;
                case "S":
                    int kind = (int)A(0); long len = A(1);
                    if (kind == 2 && diff == Diff.Expert) AddUnique(data.List(data.StarPower, part), tick, len);
                    else if (kind == 64 && part == Part.Drums && diff == Diff.Expert) AddUnique(data.DrumFills, tick, len);
                    break;
                case "E":
                    if (diff != Diff.Expert) break;
                    var text = rest.Trim('"');
                    var solos = data.List(data.Solos, part);
                    if (text == "solo") solos.Add(new Phrase { Tick = tick, Length = -1 });
                    else if (text == "soloend" && solos.Count > 0 && solos[^1].Length < 0)
                    {
                        var s = solos[^1]; s.Length = tick - s.Tick; solos[^1] = s;
                    }
                    break;
            }
        }

        private static void AddUnique(List<Phrase> list, long tick, long len)
        {
            foreach (var p in list) if (p.Tick == tick) return;
            list.Add(new Phrase { Tick = tick, Length = len });
        }

        private static void ReadFretNote(FretTrackRaw t, long tick, int n, long len)
        {
            switch (n)
            {
                case >= 0 and <= 4: t.Notes.Add(new RawFret { Tick = tick, Lane = n + 1, Length = len }); break;
                case 5: t.ForceFlip.Add(tick); break;
                case 6: t.TapTicks.Add(tick); break;
                case 7: t.Notes.Add(new RawFret { Tick = tick, Lane = 0, Length = len }); break;
            }
        }

        private static void ReadDrumNote(DrumTrackRaw t, long tick, int n)
        {
            switch (n)
            {
                case >= 0 and <= 5: t.Notes.Add(new RawDrum { Tick = tick, Lane = n, Velocity = 100 }); break;
                case 32: t.DoubleKick.Add(tick); break;
                case >= 34 and <= 38: t.Accents.Add((tick, n - 33)); break;
                case >= 40 and <= 44: t.Ghosts.Add((tick, n - 39)); break;
                case 66: t.CymbalMarkers.Add((tick, 2)); break;
                case 67: t.CymbalMarkers.Add((tick, 3)); break;
                case 68: t.CymbalMarkers.Add((tick, 4)); break;
            }
        }
    }
}
