using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace StageTourEnhanced.Charts
{
    public sealed class CustomSong
    {
        public static readonly string[] StemNames = { "song", "guitar", "bass", "rhythm", "keys", "vocals", "vocals_1", "vocals_2",
                                                      "drums", "drums_1", "drums_2", "drums_3", "drums_4", "crowd" };
        private static readonly string[] AudioExts = { ".opus", ".ogg", ".mp3", ".wav" };

        public string SourcePath;
        public bool IsSng;
        /// Rock Band CON package song: files come from the package, audio from one multitrack .mogg.
        public bool IsCon => Rb != null;
        public RbSong Rb;
        /// Why this song can't be played, if it can't (e.g. encrypted Rock Band DLC audio).
        public string Problem;
        public SongIni Ini;
        public string Id;
        public string ChartFileName;
        public readonly Dictionary<string, string> Stems = new(StringComparer.OrdinalIgnoreCase);
        public string AlbumArtFileName;

        private SngPackage _sng;
        private ConPackage _con;

        /// Every song at a path: one for an .sng file or song folder, any number for a Rock Band CON package.
        public static List<CustomSong> OpenAll(string path)
        {
            if (File.Exists(path) && !path.EndsWith(".sng", StringComparison.OrdinalIgnoreCase) && ConPackage.LooksLikeCon(path))
                return OpenCon(path);
            return new List<CustomSong> { Open(path) };
        }

        public static List<CustomSong> OpenCon(string path)
        {
            var pkg = ConPackage.Open(path);
            var dta = pkg.Find("songs/songs.dta") ?? throw new InvalidDataException($"{path}: no songs/songs.dta (not a Rock Band song package)");
            var list = new List<CustomSong>();
            foreach (var rb in RbSong.ReadAll(pkg.Read(dta.Name)))
            {
                if (!pkg.Has(rb.MidiPath)) continue;
                var s = new CustomSong { SourcePath = path, Rb = rb, _con = pkg };
                s.Ini = SongIni.FromMetadata(rb.IniValues());
                s.ChartFileName = rb.MidiPath;
                s.AlbumArtFileName = pkg.Has(rb.ArtPath) ? rb.ArtPath : null;
                s.Id = "custom_" + ShortHash(s.ReadFile(s.ChartFileName));
                if (!pkg.Has(rb.MoggPath)) s.Problem = "no .mogg audio in the package";
                else
                {
                    var head = pkg.ReadStart(rb.MoggPath, 8);
                    if (head.Length < 8 || BitConverter.ToInt32(head, 0) != 0x0A)
                        s.Problem = "its audio is encrypted (official Rock Band DLC); only unencrypted customs can be played";
                }
                list.Add(s);
            }
            if (list.Count == 0) throw new InvalidDataException($"{path}: no songs with a chart in this package");
            return list;
        }

        public static CustomSong Open(string path)
        {
            var s = new CustomSong { SourcePath = path };
            IEnumerable<string> names;
            if (File.Exists(path) && path.EndsWith(".sng", StringComparison.OrdinalIgnoreCase))
            {
                s.IsSng = true;
                s._sng = SngPackage.Open(path);
                s.Ini = SongIni.FromMetadata(s._sng.Metadata);
                names = s._sng.Files.Keys;
            }
            else if (Directory.Exists(path))
            {
                var iniPath = Path.Combine(path, "song.ini");
                s.Ini = File.Exists(iniPath) ? SongIni.Parse(TextDecoding.Decode(File.ReadAllBytes(iniPath))) : new SongIni();
                names = Directory.GetFiles(path).Select(Path.GetFileName);
            }
            else throw new FileNotFoundException("Not an .sng file or song folder", path);

            var list = names.ToList();
            s.ChartFileName = list.FirstOrDefault(n => n.Equals("notes.mid", StringComparison.OrdinalIgnoreCase))
                           ?? list.FirstOrDefault(n => n.Equals("notes.chart", StringComparison.OrdinalIgnoreCase));
            if (s.ChartFileName == null) throw new InvalidDataException($"{path}: no notes.mid or notes.chart");

            foreach (var stem in StemNames)
                foreach (var ext in AudioExts)
                {
                    var hit = list.FirstOrDefault(n => n.Equals(stem + ext, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) { s.Stems[stem] = hit; break; }
                }
            s.AlbumArtFileName = list.FirstOrDefault(n => n.StartsWith("album.", StringComparison.OrdinalIgnoreCase));

            // No name in song.ini (or the .sng metadata): use the file or folder name, like the launcher does,
            // instead of "Unknown Song".
            if (s.Ini.Get("name") == null)
                s.Ini.Values["name"] = s.IsSng ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path.TrimEnd('\\', '/'));

            s.Id = "custom_" + ShortHash(s.ReadFile(s.ChartFileName));
            return s;
        }

        public byte[] ReadFile(string name) =>
            name == null ? null : IsSng ? _sng.Read(name) : _con != null ? _con.Read(name) : File.ReadAllBytes(Path.Combine(SourcePath, name));

        /// The song's .mogg if it's a Rock Band song whose audio can be played (not encrypted).
        public byte[] ReadMoggOgg(out int oggStart)
        {
            oggStart = 0;
            if (_con == null || !_con.Has(Rb.MoggPath)) return null;
            var mogg = _con.Read(Rb.MoggPath);
            if (mogg.Length < 8) return null;
            int version = BitConverter.ToInt32(mogg, 0);
            if (version != 0x0A) throw new InvalidDataException($"{Ini.Name}: the audio is encrypted (official Rock Band DLC), only customs can be played");
            oggStart = BitConverter.ToInt32(mogg, 4);
            if (oggStart <= 0 || oggStart >= mogg.Length) throw new InvalidDataException($"{Ini.Name}: broken .mogg");
            return mogg;
        }

        public ChartData ReadChart()
        {
            var bytes = ReadFile(ChartFileName);
            return ChartFileName.EndsWith(".mid", StringComparison.OrdinalIgnoreCase)
                ? MidiChartReader.Read(bytes, Ini)
                : DotChartReader.Read(bytes);
        }

        /// How much later the notes are in the music, in ms, than the chart's own times say: "delay" in song.ini,
        /// or "Offset" in the .chart file if that is missing or 0.
        public double AudioOffsetMs => _audioOffsetMs.Value;

        // Several threads may ask for it at once. A failed read is tried again next time.
        private readonly Lazy<double> _audioOffsetMs;

        public CustomSong() => _audioOffsetMs = new Lazy<double>(ReadAudioOffsetMs, LazyThreadSafetyMode.PublicationOnly);

        private double ReadAudioOffsetMs() => Ini.DelayMs != 0 ? Ini.DelayMs
            : ChartFileName.EndsWith(".chart", StringComparison.OrdinalIgnoreCase) ? FiniteOrZero(ReadChart().ChartOffsetSeconds * 1000)
            : 0;

        private static double FiniteOrZero(double v) => double.IsFinite(v) ? v : 0;

        public ProcessedChart Load() => ChartProcessor.Process(ReadChart(), Ini);

        private static string ShortHash(byte[] data)
        {
            using var sha = SHA256.Create();
            var h = sha.ComputeHash(data ?? Array.Empty<byte>());
            return BitConverter.ToString(h, 0, 8).Replace("-", "").ToLowerInvariant();
        }
    }
}
