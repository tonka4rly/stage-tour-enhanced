using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BepInEx.Configuration;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthClient.Common.Helpers;
using RebirthCommon.Parsing;
using RebirthCommon.Song;
using StageTourEnhanced.Audio;
using StageTourEnhanced.Charts;

namespace StageTourEnhanced
{
    internal static unsafe class CustomSongs
    {
        public const string IdPrefix = "custom_";

        public sealed class Entry
        {
            public CustomSong Song;
            public long LengthMs;
            public double Bpm;
            public long FirstNoteMs;
            public JsonObject Difficulty;
            public string ChartHash;
            public long FileSize;
        }

        public static readonly Dictionary<string, Entry> ById = new();
        private static ConfigEntry<string> _folders;
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<bool> ArcadeRechart;
        public static ConfigEntry<bool> ArcadeMix;
        /// One switch per part the arcade mix may use, indexed by ArcadeMix.Source.
        public static readonly ConfigEntry<bool>[] MixParts = new ConfigEntry<bool>[6];

        public static bool IsCustom(string id) => id != null && id.StartsWith(IdPrefix, StringComparison.Ordinal) && ById.ContainsKey(id);

        public static void Init(ConfigFile config, Harmony harmony)
        {
            var defaultFolder = Path.Combine(BepInEx.Paths.GameRootPath, "CustomSongs");
            _folders = config.Bind("Songs", "Folders", defaultFolder,
                "Folders to scan for custom songs (.sng files, Clone Hero song folders or Rock Band CON packages). Separate multiple folders with ';'.");
            Enabled = config.Bind("Songs", "Enabled", true, "Show custom songs in the song list (takes effect after a restart).");
            ArcadeRechart = config.Bind("Arcade", "Rechart", true,
                "Re-chart the 4-lane and 5-lane arcade charts for two thumbs: no chords under one thumb, fast notes alternate thumbs, " +
                "fast repeats go to yellow and dense runs become chords. Applies from the next song; difficulty ratings update after a restart.");
            StageTourEnhanced.Charts.ArcadeRechart.Enabled = ArcadeRechart.Value;
            ArcadeMix = config.Bind("Arcade", "MixInstruments", false,
                "Build the arcade charts from the most fun part in each section (guitar, rhythm, bass, keys, drums or the vocal melody) " +
                "instead of always the lead guitar. Difficulty ratings follow; applies from the next song, ratings after a restart.");
            StageTourEnhanced.Charts.ArcadeMix.Enabled = ArcadeMix.Value;
            foreach (StageTourEnhanced.Charts.ArcadeMix.Source s in Enum.GetValues(typeof(StageTourEnhanced.Charts.ArcadeMix.Source)))
            {
                var src = s;
                var entry = config.Bind("Arcade", "Mix" + src, true, $"Let the arcade mix use the {src} part (only when MixInstruments is on).");
                StageTourEnhanced.Charts.ArcadeMix.Allowed[(int)src] = entry.Value;
                MixParts[(int)src] = entry;
            }
            Directory.CreateDirectory(defaultFolder);

            Scan();

            Patch(harmony, typeof(SongContainer).GetMethod("LoadSongs", BindingFlags.Public | BindingFlags.Static), nameof(LoadSongsPrefix));
            var loadSongs = typeof(SongContainer).GetMethod("LoadSongs", BindingFlags.Public | BindingFlags.Static);
            if (loadSongs != null) harmony.Patch(loadSongs, finalizer: new HarmonyMethod(typeof(CustomSongs).GetMethod(nameof(LoadSongsFinalizer), BindingFlags.Static | BindingFlags.NonPublic)));
            Patch(harmony, typeof(SongEntryExtensions.__c__DisplayClass1_0).GetMethod("_LoadChart_b__0"), nameof(LoadChartPrefix));
            Patch(harmony, typeof(SongEntryExtensions.__c__DisplayClass0_0).GetMethod("_LoadAudio_b__0"), nameof(LoadAudioPrefix));
            Patch(harmony, typeof(SongEntryExtensions.__c__DisplayClass3_0).GetMethod("_LoadLipSync_b__0"), nameof(LoadLipSyncPrefix));
            Patch(harmony, typeof(RebirthClient.Common.Song.SongManager).GetMethod("GetSongNode"), nameof(GetSongNodePrefix));
            foreach (var name in new[] { "Dispose" }) // not _Dispose: a 16-byte stub that only closes the file
            {
                var dm = AccessTools.Method(typeof(RebirthClient.Common.Song.SongNode), name);
                if (dm != null) harmony.Patch(dm, prefix: new HarmonyMethod(typeof(CustomSongs), nameof(SongNodeDisposePrefix)));
            }
        }

        private static void Patch(Harmony harmony, MethodInfo target, string prefix)
        {
            if (target == null) { Plugin.L.LogError($"CustomSongs: hook target for {prefix} not found"); return; }
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(CustomSongs).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)));
        }

        private static void Scan()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var paths = new List<string>();
            foreach (var folder in _folders.Value.Split(';').Select(f => f.Trim()).Where(f => f.Length > 0))
            {
                if (!Directory.Exists(folder)) { Plugin.L.LogWarning($"Song folder not found: {folder}"); continue; }
                paths.AddRange(FindSongs(folder));
            }
            paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // Songs are read in parallel (chart parsing is the slow part), and a song whose chart and
            // song.ini haven't changed since last launch skips parsing entirely (song-cache.json).
            var cache = SongCache.Load();
            var opts = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };

            // 1. Open every song (reads its info and identifies it by its chart). A Rock Band CON
            //    package can hold many songs, so this gives a list per path.
            var opened = new List<CustomSong>[paths.Count];
            var openProblems = new string[paths.Count];
            System.Threading.Tasks.Parallel.For(0, paths.Count, opts, i =>
            {
                try { opened[i] = CustomSong.OpenAll(paths[i]); }
                catch (Exception e) { openProblems[i] = e.Message; }
            });
            var songs = new List<CustomSong>(); var songPaths = new List<string>(); var problemList = new List<string>();
            for (int i = 0; i < paths.Count; i++)
            {
                if (opened[i] == null) { songs.Add(null); songPaths.Add(paths[i]); problemList.Add(openProblems[i]); continue; }
                foreach (var s in opened[i])
                {
                    songs.Add(s);
                    songPaths.Add(opened[i].Count > 1 || s.IsCon ? $"{paths[i]} ({s.Ini.Name})" : paths[i]);
                    problemList.Add(s.Problem);
                }
            }
            var problems = problemList.ToArray();
            var stampPaths = new string[songs.Count];
            for (int i = 0; i < songs.Count; i++) stampPaths[i] = songs[i]?.SourcePath ?? songPaths[i];

            // 2. The same chart in two places is one song: keep the first, like before.
            var first = new List<int>();
            var seen = new HashSet<string>(ById.Keys);
            for (int i = 0; i < songs.Count; i++)
                if (songs[i] != null && problems[i] == null && seen.Add(songs[i].Id)) first.Add(i);

            // 3. Read the charts in parallel, or take them from the cache when nothing has changed.
            var results = new Entry[songs.Count];
            int fromCache = 0;
            System.Threading.Tasks.Parallel.ForEach(first, opts, i =>
            {
                var song = songs[i];
                try
                {
                    var stamp = SongCache.Stamp(stampPaths[i]);
                    var entry = cache.Get(song.Id, stamp, song);
                    if (entry != null) System.Threading.Interlocked.Increment(ref fromCache);
                    else
                    {
                        var pc = song.Load();
                        var chart = song.ReadFile(song.ChartFileName);
                        entry = new Entry
                        {
                            Song = song,
                            LengthMs = song.Ini.SongLengthMs > 0 ? song.Ini.SongLengthMs : pc.LastNoteMicros / 1000 + 3000,
                            Bpm = Math.Round(60_000_000.0 / pc.Tempo.MicrosPerQuarterAt(Math.Min(1, pc.Tempo.TempoTicks.Count - 1)), 2),
                            FirstNoteMs = FirstNoteMs(pc),
                            Difficulty = Ratings.Build(pc),
                            ChartHash = Convert.ToBase64String(MD5.HashData(chart)),
                            FileSize = song.IsSng ? new FileInfo(song.SourcePath).Length : chart.Length,
                        };
                        cache.Put(song.Id, stamp, entry);
                    }
                    if (entry.Difficulty.Count <= 1) problems[i] = "no playable guitar/bass/drums parts";
                    else results[i] = entry;
                }
                catch (Exception e) { problems[i] = e.Message; }
            });

            for (int i = 0; i < songs.Count; i++)
            {
                if (problems[i] != null) { Plugin.L.LogWarning($"Skipping {songPaths[i]}: {problems[i]}"); continue; }
                var e = results[i];
                if (e != null) ById[e.Song.Id] = e;
            }
            cache.Save(ById.Keys);
            Plugin.L.LogInfo($"Custom songs: {ById.Count} loaded in {sw.Elapsed.TotalSeconds:0.0}s ({fromCache} from cache)");
        }

        /// Results of reading each song's chart, so unchanged songs load instantly next launch.
        private sealed class SongCache
        {
            // 3: arcade charts and their ratings. The arcade options change those charts and so their ratings:
            // 10 + 1 (re-chart) + 2 (instrument mix) + 4 x the parts the mix may use, so changing any rebuilds the cache.
            private static int Version => !StageTourEnhanced.Charts.ArcadeRechart.Enabled && !StageTourEnhanced.Charts.ArcadeMix.Enabled ? 3
                : 10 + (StageTourEnhanced.Charts.ArcadeRechart.Enabled ? 1 : 0)
                  + (StageTourEnhanced.Charts.ArcadeMix.Enabled ? 2 + 4 * StageTourEnhanced.Charts.ArcadeMix.AllowedMask : 0);
            private readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonObject> _items = new();
            private bool _dirty;
            private static string FilePath => Path.Combine(Plugin.DataDir, "song-cache.json");

            public static SongCache Load()
            {
                var c = new SongCache();
                try
                {
                    if (!File.Exists(FilePath)) return c;
                    var root = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
                    if (root?["v"]?.GetValue<int>() != Version || root["songs"] is not JsonObject songs) return c;
                    foreach (var kv in songs) if (kv.Value is JsonObject o) c._items[kv.Key] = o;
                }
                catch (Exception e) { Plugin.L.LogWarning("Song cache unreadable, rebuilding it: " + e.Message); }
                return c;
            }

            /// Changes when the song's info (song.ini / .sng file) changes; the chart itself is covered by the song id.
            public static string Stamp(string path)
            {
                if (File.Exists(path)) { var f = new FileInfo(path); return f.Length + ":" + f.LastWriteTimeUtc.Ticks; }
                var ini = Path.Combine(path, "song.ini");
                if (!File.Exists(ini)) return "noini";
                var fi = new FileInfo(ini);
                return fi.Length + ":" + fi.LastWriteTimeUtc.Ticks;
            }

            public Entry Get(string id, string stamp, CustomSong song)
            {
                if (!_items.TryGetValue(id, out var o)) return null;
                try
                {
                    if (o["k"]?.ToString() != stamp) return null;
                    return new Entry
                    {
                        Song = song,
                        LengthMs = o["len"]!.GetValue<long>(),
                        Bpm = o["bpm"]!.GetValue<double>(),
                        FirstNoteMs = o["first"]!.GetValue<long>(),
                        Difficulty = JsonNode.Parse(o["diff"]!.ToString())!.AsObject(),
                        ChartHash = o["hash"]!.ToString(),
                        FileSize = o["size"]!.GetValue<long>(),
                    };
                }
                catch { return null; }
            }

            public void Put(string id, string stamp, Entry e)
            {
                _items[id] = new JsonObject
                {
                    ["k"] = stamp, ["len"] = e.LengthMs, ["bpm"] = double.IsFinite(e.Bpm) ? e.Bpm : 120.0, ["first"] = e.FirstNoteMs,
                    ["diff"] = e.Difficulty.ToJsonString(), ["hash"] = e.ChartHash, ["size"] = e.FileSize,
                };
                _dirty = true;
            }

            public void Save(IEnumerable<string> keep)
            {
                try
                {
                    var keepSet = new HashSet<string>(keep);
                    // Drop songs that are gone so the file doesn't grow forever.
                    foreach (var k in _items.Keys.ToList()) if (!keepSet.Contains(k)) { _items.TryRemove(k, out _); _dirty = true; }
                    if (!_dirty) return;
                    var songs = new JsonObject();
                    foreach (var kv in _items) songs[kv.Key] = JsonNode.Parse(kv.Value.ToJsonString());
                    var tmp = FilePath + ".tmp";
                    File.WriteAllText(tmp, new JsonObject { ["v"] = Version, ["songs"] = songs }.ToJsonString());
                    File.Copy(tmp, FilePath, true);
                    File.Delete(tmp);
                }
                catch (Exception e) { Plugin.L.LogWarning("Couldn't save the song cache: " + e.Message); }
            }
        }

        private static IEnumerable<string> FindSongs(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                string[] files, dirs;
                try { files = Directory.GetFiles(dir); dirs = Directory.GetDirectories(dir); } catch { continue; }
                foreach (var f in files)
                {
                    if (f.EndsWith(".sng", StringComparison.OrdinalIgnoreCase)) yield return f;
                    else if (MaybeCon(f) && Charts.ConPackage.LooksLikeCon(f)) yield return f; // Rock Band CON/LIVE package
                }
                if (files.Any(f => Path.GetFileName(f).Equals("notes.chart", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f).Equals("notes.mid", StringComparison.OrdinalIgnoreCase)))
                    yield return dir;
                foreach (var d in dirs) stack.Push(d);
            }
        }

        // Files that are never Rock Band packages, so their first bytes aren't worth reading.
        private static readonly HashSet<string> NotCon = new(StringComparer.OrdinalIgnoreCase)
        {
            ".ogg", ".opus", ".mp3", ".wav", ".flac", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ini", ".mid", ".midi",
            ".chart", ".txt", ".json", ".dta", ".mogg", ".mp4", ".webm", ".avi", ".mkv", ".zip", ".rar", ".7z", ".exe", ".dll",
            ".db", ".bak", ".lnk", ".cfg", ".xml", ".pdf", ".md", ".html", ".url", ".milo_xbox", ".png_xbox", ".rba", ".pkg",
        };

        private static bool MaybeCon(string file) => !NotCon.Contains(Path.GetExtension(file));

        private static long FirstNoteMs(ProcessedChart pc)
        {
            long first = long.MaxValue;
            foreach (var fp in pc.Frets.Values) foreach (var d in fp.Diffs) if (d.Count > 0) first = Math.Min(first, d[0].Micros);
            if (pc.Drums != null) foreach (var d in pc.Drums.Diffs) if (d.Count > 0) first = Math.Min(first, d[0].Micros);
            return first == long.MaxValue ? 0 : first / 1000;
        }

        // The song list the game is building (its own manifest, as read) and which custom songs went into it.
        private static string _baseManifest;
        private static List<string> _mergedIds;
        private static bool _bypass;

        private static void LoadSongsPrefix(Il2CppReferenceArray<RebirthCommon.IO.Native.NativeArray<byte>> arrays)
        {
            if (_bypass) return;
            _baseManifest = null; _mergedIds = null;
            try
            {
                if (arrays == null || arrays.Length == 0 || ById.Count == 0) return;
                Ownership.Poll();
                if (Ownership.Current == Ownership.State.NotOwned || !Enabled.Value) return;
                var baseArr = arrays[0];
                var ptr = (byte*)Raw.ReadPtr(baseArr, "<Ptr>k__BackingField");
                int len = Raw.ReadInt(baseArr, "<Length>k__BackingField");
                var json = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, len)).TrimStart('\uFEFF');
                var ids = ById.Keys.ToList();
                var merged = Merge(json, ids, out var added, log: true);
                if (merged == null) return;
                _baseManifest = json; _mergedIds = added;
                arrays[0] = merged;
                Plugin.L.LogInfo($"Merged {added.Count} custom song(s) into the song manifest");
            }
            catch (Exception ex)
            {
                Plugin.L.LogError($"Manifest merge failed (custom songs won't appear): {ex}");
            }
        }

        /// If the game can't build its song list with the custom songs in it, it shows no songs at all, its own
        /// included. So: find the custom songs it can't take, leave those out and build the list again.
        private static Exception LoadSongsFinalizer(Exception __exception, ref SongContainer __result,
            Il2CppReferenceArray<RebirthCommon.IO.Native.NativeArray<byte>> arrays)
        {
            if (_bypass || _baseManifest == null || _mergedIds == null || arrays == null) return __exception;
            if (__exception == null)
            {
                // The game may also swallow the error itself and hand back an empty list.
                int count = -1;
                try { count = __result?._songList?.Length ?? 0; } catch { }
                if (count != 0) { _baseManifest = null; _mergedIds = null; return null; }
                __exception = new InvalidOperationException("the song list came back empty");
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Plugin.L.LogError($"The game couldn't load the song list with {_mergedIds.Count} custom songs ({__exception.Message}). Looking for the songs it can't take...");
            string json = _baseManifest;
            var ids = _mergedIds;
            _baseManifest = null; _mergedIds = null;
            try
            {
                // Songs that load fine in a group are kept; a group that fails is split until the bad ones are found.
                var good = new List<string>(); var bad = new List<string>();
                var stack = new Stack<List<string>>();
                stack.Push(ids);
                int tries = 0;
                while (stack.Count > 0 && tries < 400)
                {
                    var group = stack.Pop();
                    tries++;
                    if (TryLoad(json, group, arrays) != null) { good.AddRange(group); continue; }
                    if (group.Count == 1) { bad.Add(group[0]); continue; }
                    int half = group.Count / 2;
                    stack.Push(group.GetRange(half, group.Count - half));
                    stack.Push(group.GetRange(0, half));
                }
                foreach (var id in bad)
                    Plugin.L.LogWarning($"Left out of the song list (the game can't load it): {(ById.TryGetValue(id, out var e) ? e.Song.SourcePath + " (" + e.Song.Ini.Name + ")" : id)}");

                // Each group loaded on its own; if all of them together still fail, use as many as fit.
                var result = TryLoad(json, good, arrays);
                if (result == null && good.Count > 0)
                {
                    int lo = 0, hi = good.Count;
                    while (lo < hi && tries++ < 450)
                    {
                        int mid = (lo + hi + 1) / 2;
                        if (TryLoad(json, good.GetRange(0, mid), arrays) != null) lo = mid; else hi = mid - 1;
                    }
                    Plugin.L.LogWarning($"Only {lo} of {good.Count} custom songs fit in the game's song list.");
                    good = good.GetRange(0, lo);
                    result = TryLoad(json, good, arrays);
                }
                if (result == null) { good = new List<string>(); result = TryLoad(json, good, arrays); }
                if (result == null) return __exception.Message == "the song list came back empty" ? null : __exception;
                // Songs that didn't make it can't be played: forget them for this session.
                var keep = new HashSet<string>(good);
                foreach (var id in ids) if (!keep.Contains(id)) ById.Remove(id);
                __result = result;
                Plugin.L.LogInfo($"Song list loaded with {good.Count} custom song(s), {ids.Count - good.Count} left out ({tries} tries, {sw.Elapsed.TotalSeconds:0.0}s).");
                return null;
            }
            catch (Exception e)
            {
                Plugin.L.LogError("Couldn't recover the song list: " + e);
                return __exception;
            }
        }

        private static SongContainer TryLoad(string json, List<string> ids, Il2CppReferenceArray<RebirthCommon.IO.Native.NativeArray<byte>> arrays)
        {
            _bypass = true;
            try
            {
                var merged = ids.Count == 0 ? null : Merge(json, ids, out _, log: false);
                if (merged != null) arrays[0] = merged;
                else if (ids.Count == 0)
                {
                    var bytes = Encoding.UTF8.GetBytes(json);
                    arrays[0] = ToNative(bytes);
                }
                var c = SongContainer.LoadSongs(arrays);
                return c != null && (c._songList?.Length ?? 0) > 0 ? c : null;
            }
            catch { return null; }
            finally { _bypass = false; }
        }

        private static RebirthCommon.IO.Native.NativeArray<byte> ToNative(byte[] bytes)
        {
            var arr = RebirthCommon.IO.Native.NativeArray<byte>.Alloc(bytes.Length);
            var dst = (byte*)Raw.ReadPtr(arr, "<Ptr>k__BackingField");
            fixed (byte* s = bytes) Buffer.MemoryCopy(s, dst, bytes.Length, bytes.Length);
            return arr;
        }

        /// The game's manifest with these custom songs added, or null if nothing could be added.
        private static RebirthCommon.IO.Native.NativeArray<byte> Merge(string json, List<string> ids, out List<string> added, bool log)
        {
            added = new List<string>();
            var root = JsonNode.Parse(json)!.AsObject();
            var songs = root["Songs"]!.AsObject();
            var genres = root["Genres"] as JsonObject;
            int skipped = 0;
            // The game files genres by lower-case name, so "Ballad", "BALLAD" and its own "ballad" are one genre.
            // Use one spelling per genre (the game's own if it has it), or its song list fails to load at all.
            var genreNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var lowerSeen = new Dictionary<string, string>(StringComparer.Ordinal);
            if (genres != null)
                foreach (var kv in genres)
                {
                    if (!genreNames.ContainsKey(kv.Key.Trim())) genreNames[kv.Key.Trim()] = kv.Key;
                    lowerSeen[kv.Key.Trim().ToLowerInvariant()] = kv.Key;
                }
            foreach (var id in ids)
            {
                if (!ById.TryGetValue(id, out var e)) continue;
                // One odd song (missing tempo, strange numbers in its song.ini...) must never hide the rest.
                try
                {
                    var raw = GenreOf(e);
                    if (!genreNames.TryGetValue(raw, out var g))
                    {
                        // Also catch spellings that only match once lower-cased the way the game does it.
                        if (!lowerSeen.TryGetValue(raw.ToLowerInvariant(), out g)) { g = raw; lowerSeen[raw.ToLowerInvariant()] = raw; }
                        genreNames[raw] = g;
                    }
                    var node = BuildManifestEntry(e, g);
                    node.ToJsonString(); // throws here, not later for the whole list, if the entry can't be written
                    songs[id] = node;
                    if (genres != null && !genres.ContainsKey(g)) genres[g] = new JsonArray();
                    added.Add(id);
                }
                catch (Exception ex)
                {
                    skipped++;
                    songs.Remove(id);
                    if (log) Plugin.L.LogWarning($"Skipping {e.Song.SourcePath}: couldn't add it to the song list ({ex.Message})");
                }
            }
            if (log && skipped > 0) Plugin.L.LogWarning($"{skipped} custom song(s) skipped, {added.Count} added.");
            if (added.Count == 0) return null;
            return ToNative(Encoding.UTF8.GetBytes(root.ToJsonString()));
        }

        private static string GenreOf(Entry e)
        {
            var g = e.Song.Ini.Genre;
            return string.IsNullOrWhiteSpace(g) ? "Custom" : System.Text.RegularExpressions.Regex.Replace(g.Trim(), @"\s+", " ");
        }

        private static JsonObject BuildManifestEntry(Entry e, string genre)
        {
            var ini = e.Song.Ini;
            long preview = ini.PreviewStartMs > 0 ? ini.PreviewStartMs : e.LengthMs * 3 / 10;
            string hash = e.ChartHash;
            long fileSize = e.FileSize;
            if (hash == null)
            {
                var chartBytes = e.Song.ReadFile(e.Song.ChartFileName);
                hash = Convert.ToBase64String(MD5.HashData(chartBytes));
                fileSize = e.Song.IsSng ? new FileInfo(e.Song.SourcePath).Length : chartBytes.Length;
            }

            return new JsonObject
            {
                ["Song"] = new JsonObject
                {
                    ["Name"] = ini.Name ?? Path.GetFileNameWithoutExtension(e.Song.SourcePath),
                    ["Artist"] = ini.Artist ?? "",
                    ["Album"] = ini.Album ?? "",
                    ["Genre"] = new JsonArray(genre),
                    ["Year"] = ini.Year,
                    ["AlbumTrack"] = ini.GetInt("album_track", 0),
                    ["SongLength"] = e.LengthMs,
                    ["BPM"] = double.IsFinite(e.Bpm) && e.Bpm > 0 ? e.Bpm : 120.0,
                    ["Cover"] = false,
                },
                ["Chart"] = new JsonObject
                {
                    ["Author"] = new JsonArray(ini.Charter ?? ""),
                    ["PreviewStart"] = preview,
                    ["PreviewEnd"] = Math.Min(e.LengthMs, preview + 30_000),
                    ["AudioStart"] = 0,
                    ["FileSize"] = fileSize,
                    ["ChartHash"] = hash,
                    ["AudioHash"] = hash,
                },
                ["Difficulty"] = JsonNode.Parse(e.Difficulty.ToJsonString()),
                ["Credits"] = new JsonObject(),
            };
        }

        private static bool LoadChartPrefix(SongEntryExtensions.__c__DisplayClass1_0 __instance, ref Chart __result)
        {
            var id = __instance?.song?.Id;
            ApiGuard.CustomSongActive = IsCustom(id);
            if (!IsCustom(id)) return true;
            if (!Ownership.Allowed)
            {
                Plugin.L.LogError("Custom songs need a copy of Stage Tour owned on Steam.");
                __result = null;
                return false;
            }
            var e = ById[id];
            Trace.Write($"chart: start '{e.Song.Ini.Name}'");
            try
            {
                var pc = e.Song.Load();
                Trace.Write("chart: parsed, building");
                __result = ChartBuilder.Build(pc, e.LengthMs * 1000);
                Trace.Write("chart: built");
                try
                {
                    bool multiStem = e.Song.IsCon ? e.Song.Rb.Channels.Select(c => c.Stem).Distinct().Count() > 1 : e.Song.Stems.Count > 1;
                    bool vocalStem = e.Song.IsCon ? e.Song.Rb.Channels.Any(c => c.Stem == "vocals")
                                   : e.Song.Stems.Keys.Any(k => k.StartsWith("vocals", StringComparison.OrdinalIgnoreCase));
                    var plan = StageTourEnhanced.Charts.VenuePlanner.Build(pc, e.Song.Ini.Genre, e.LengthMs * 1000, hasVocals: vocalStem || !multiStem);
                    VenueWriter.Write(__result, plan);
                    Trace.Write("venue: " + plan);
                    var drumAnims = StageTourEnhanced.Charts.DrumAnimPlanner.Build(pc);
                    VenueWriter.WriteDrummer(__result, drumAnims);
                    Trace.Write($"drummer: {drumAnims.Count} animation changes");
                    Plugin.L.LogInfo($"[venue] {e.Song.Ini.Name}: {plan}");
                }
                catch (Exception ve) { Plugin.L.LogError($"[venue] {e.Song.Ini.Name}: {ve}"); }
                Plugin.L.LogInfo($"[chart] built '{e.Song.Ini.Name}'");
                if (pc.ArcadeMixPlan != null) Plugin.L.LogInfo($"[arcade] {e.Song.Ini.Name} mix: {pc.ArcadeMixPlan}");
            }
            catch (Exception ex)
            {
                Plugin.L.LogError($"[chart] '{e.Song.Ini.Name}' failed: {ex}");
                __result = null;
            }
            return false;
        }

        private static bool LoadAudioPrefix(SongEntryExtensions.__c__DisplayClass0_0 __instance, ref RebirthClient.Common.Audio.SongAudio __result)
        {
            var id = __instance?.song?.Id;
            if (!IsCustom(id)) return true;
            var e = ById[id];
            try
            {
                var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var ex = __instance.excludedStems;
                if (ex != null)
                {
                    var list = new List<RebirthCommon.Info.SongStem>();
                    for (int i = 0; i < ex.Length; i++) list.Add(ex[i]);
                    foreach (var n in CustomAudio.GameStemNames(list)) excluded.Add(n);
                }

                Trace.Write($"audio: start '{e.Song.Ini.Name}' excluded=[{string.Join(",", excluded)}] speed={__instance.speed}");
                var (inst, lengthMs) = CustomAudio.Create(e.Song, excluded, System.Threading.CancellationToken.None);
                var instance = new FMOD.Studio.EventInstance { handle = inst };
                Trace.Write("audio: waitTillReady");
                bool ready = RebirthClient.Common.Audio.FMODExtensions.waitTillReady(instance, __instance.cancellation, 10f);
                Trace.Write($"audio: ready={ready}, creating SongAudio");
                __result = new RebirthClient.Common.Audio.SongAudio(instance, e.Song.Ini.Name, lengthMs, __instance.speed);
                Trace.Write("audio: SongAudio created");
            }
            catch (Exception ex)
            {
                Plugin.L.LogError($"[audio] '{e.Song.Ini.Name}' failed: {ex}");
                __result = null;
            }
            return false;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RebirthClient.Common.Song.SongNode> FakeNodes = new();

        private static bool GetSongNodePrefix(string id, ref RebirthClient.Common.Song.SongNode __result)
        {
            if (!IsCustom(id)) return true;
            try
            {
                if (FakeNodes.TryGetValue(id, out var cached) && cached._AlbumArt_k__BackingField == null && ById[id].Song.AlbumArtFileName != null)
                    cached._AlbumArt_k__BackingField = LoadAlbumArt(ById[id].Song); // cover was deleted somewhere: load it again
                if (!FakeNodes.TryGetValue(id, out var node))
                {
                    var ptr = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_new(Il2CppInterop.Runtime.Il2CppClassPointerStore<RebirthClient.Common.Song.SongNode>.NativeClassPtr);
                    node = new RebirthClient.Common.Song.SongNode(ptr);
                    node._Id_k__BackingField = id;
                    node._AlbumArt_k__BackingField = LoadAlbumArt(ById[id].Song);
                    FakeNodes[id] = node;
                    Trace.Write($"node: placeholder for {id}");
                }
                __result = node;
            }
            catch (Exception ex)
            {
                Plugin.L.LogError($"GetSongNode placeholder failed for {id}: {ex}");
                __result = null;
            }
            return false;
        }

        // The game disposes song nodes after a song, which deletes their cover art. Ours are kept for the whole
        // session (official ones are reloaded each time), so they must not be disposed: covers went white.
        private static bool SongNodeDisposePrefix(RebirthClient.Common.Song.SongNode __instance)
        {
            try
            {
                var id = __instance?._Id_k__BackingField;
                if (id != null && FakeNodes.TryGetValue(id, out var node) && node.Pointer == __instance.Pointer) return false;
            }
            catch { }
            return true;
        }

        private static UnityEngine.Texture2D LoadAlbumArt(CustomSong song)
        {
            try
            {
                var bytes = song.ReadFile(song.AlbumArtFileName);
                if (bytes == null) return null;
                if (song.AlbumArtFileName.EndsWith(".png_xbox", StringComparison.OrdinalIgnoreCase)) bytes = Charts.XboxImage.ToPng(bytes, true);
                else if (song.AlbumArtFileName.EndsWith(".png_ps3", StringComparison.OrdinalIgnoreCase)) bytes = Charts.XboxImage.ToPng(bytes, false);
                var tex = new UnityEngine.Texture2D(2, 2);
                if (!ImageLoader.Load(tex, bytes)) return null;
                UnityEngine.Object.DontDestroyOnLoad(tex);
                tex.hideFlags = UnityEngine.HideFlags.DontUnloadUnusedAsset;
                return tex;
            }
            catch (Exception ex) { Plugin.L.LogWarning($"Album art for {song.Ini.Name}: {ex.Message}"); return null; }
        }

        private static bool LoadLipSyncPrefix(SongEntryExtensions.__c__DisplayClass3_0 __instance, ref LipSyncData __result)
        {
            var id = __instance?.song?.Id;
            if (!IsCustom(id)) return true;
            var data = new LipSyncData();
            try
            {
                var pc = ById[id].Song.Load();
                var keys = StageTourEnhanced.Charts.LipSyncPlanner.Build(pc.Vocals);
                if (keys.Count == 0) keys.Add(new StageTourEnhanced.Charts.LipSyncPlanner.Key(0, -1, 0, ""));
                LipSyncWriter.Fill(data.Visemes, keys);
                Trace.Write($"lipsync: {keys.Count} keys for {id}");
            }
            catch (Exception e) { Plugin.L.LogError($"[lipsync] {id}: {e}"); }
            __result = data;
            return false;
        }
    }
}
