using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using StageTourEnhanced.Charts;

namespace StageTourEnhanced.Audio
{
    internal static unsafe class CustomAudio
    {
        private static readonly Dictionary<string, string[]> StemSources = new()
        {
            ["BackingTrack"] = new[] { "song" },
            ["Guitar"] = new[] { "guitar" },
            ["Bass"] = new[] { "bass" },
            ["Rhythm"] = new[] { "rhythm" },
            ["Keys"] = new[] { "keys" },
            ["Drums"] = new[] { "drums", "drums_1", "drums_2", "drums_3", "drums_4" },
            ["Vocals"] = new[] { "vocals", "vocals_1", "vocals_2" },
        };
        private static readonly Dictionary<RebirthCommon.Info.SongStem, string> StemEnumNames = new()
        {
            [RebirthCommon.Info.SongStem.BackingTrack] = "BackingTrack", [RebirthCommon.Info.SongStem.Guitar] = "Guitar",
            [RebirthCommon.Info.SongStem.Bass] = "Bass", [RebirthCommon.Info.SongStem.Rhythm] = "Rhythm",
            [RebirthCommon.Info.SongStem.Keys] = "Keys", [RebirthCommon.Info.SongStem.Drums] = "Drums",
            [RebirthCommon.Info.SongStem.Vocals] = "Vocals",
        };

        private sealed class Session
        {
            public readonly Dictionary<string, IntPtr> Sounds = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<IntPtr> Buffers = new();
            public bool Released;
        }

        private static readonly ConcurrentDictionary<long, Session> Sessions = new();
        private static long _nextSession;
        private static readonly Fmod.EventCallback CallbackDelegate = OnEvent;
        private static readonly IntPtr CallbackPtr = Marshal.GetFunctionPointerForDelegate(CallbackDelegate);

        public static (IntPtr instance, int lengthMs) Create(CustomSong song, ICollection<string> excludedGameStems, CancellationToken token)
        {
            var (core, studio) = Fmod.Systems();
            var session = new Session();

            var decoded = GetDecoded(core, song);
            if (decoded.Count == 0) throw new InvalidOperationException($"{song.Ini.Name}: no playable audio");

            int rate = decoded.Values.First().Rate;
            long frames = decoded.Values.Max(b => b.Frames * (long)rate / b.Rate);
            // The audio moves, not the notes: the chart stays the same for scores and for other players.
            long skip = AudioTiming.SkipFrames(song.AudioOffsetMs, frames, rate);
            frames -= skip;
            int lengthMs = (int)(frames * 1000 / rate);

            foreach (var (gameStem, sources) in StemSources)
            {
                if (excludedGameStems.Contains(gameStem)) continue;
                var parts = sources.Where(decoded.ContainsKey).Select(s => decoded[s]).ToList();
                if (parts.Count == 0) continue;

                long bytes = frames * 2 * sizeof(short);
                var buf = Marshal.AllocHGlobal((IntPtr)bytes);
                try
                {
                    Mix(parts, (short*)buf, frames, rate, skip);
                    var ex = Fmod.CREATESOUNDEXINFO.Create();
                    ex.length = (uint)bytes; ex.numchannels = 2; ex.defaultfrequency = rate; ex.format = Fmod.FORMAT_PCM16;

                    Fmod.Check(Fmod.FMOD_System_CreateSound(core, (byte*)buf, Fmod.OPENMEMORY | Fmod.OPENRAW | Fmod.CREATESAMPLE | Fmod.LOOP_OFF | Fmod.MODE_2D, ref ex, out var sound), "createSound " + gameStem);
                    session.Sounds[gameStem] = sound;
                    Trace.Write($"audio: created sound {gameStem} 0x{sound.ToInt64():X} ({bytes / 1048576} MB)");
                }
                finally { Marshal.FreeHGlobal(buf); }
            }

            long id = Interlocked.Increment(ref _nextSession);
            Sessions[id] = session;
            var path = System.Text.Encoding.UTF8.GetBytes("event:/Music/SongInstance\0");
            IntPtr desc, inst;
            fixed (byte* p = path) Fmod.Check(Fmod.FMOD_Studio_System_GetEvent(studio, p, out desc), "getEvent");
            Fmod.Check(Fmod.FMOD_Studio_EventDescription_CreateInstance(desc, out inst), "createInstance");
            Fmod.FMOD_Studio_EventInstance_SetUserData(inst, (IntPtr)id);
            Fmod.Check(Fmod.FMOD_Studio_EventInstance_SetCallback(inst, CallbackPtr, Fmod.CB_DESTROYED | Fmod.CB_CREATE_PROGRAMMER_SOUND | Fmod.CB_DESTROY_PROGRAMMER_SOUND), "setCallback");
            Fmod.FMOD_Studio_EventInstance_SetPaused(inst, 1);
            Fmod.FMOD_Studio_EventInstance_Start(inst);
            Fmod.FMOD_Studio_EventInstance_Release(inst);
            Fmod.FMOD_Studio_System_FlushCommands(studio);
            Trace.Write($"audio: event 0x{inst.ToInt64():X} session {id} started (paused)");
            Plugin.L.LogInfo($"[audio] {song.Ini.Name}: {session.Sounds.Count} stems ({string.Join(", ", session.Sounds.Keys)}), {lengthMs / 1000.0:0.0}s @ {rate} Hz{(skip != 0 ? $", offset {skip * 1000.0 / rate:0} ms" : "")}");
            return (inst, lengthMs);
        }

        public static IEnumerable<string> GameStemNames(IEnumerable<RebirthCommon.Info.SongStem> stems)
        {
            foreach (var s in stems) if (StemEnumNames.TryGetValue(s, out var n)) yield return n;
        }

        private static int OnEvent(uint type, IntPtr instance, IntPtr parameters)
        {
            try
            {
                Fmod.FMOD_Studio_EventInstance_GetUserData(instance, out var ud);
                if (!Sessions.TryGetValue((long)ud, out var session)) return Fmod.OK;

                if (type == Fmod.CB_CREATE_PROGRAMMER_SOUND)
                {
                    var props = (Fmod.PROGRAMMER_SOUND_PROPERTIES*)parameters;
                    var name = Marshal.PtrToStringUTF8(props->name) ?? "";
                    if (session.Sounds.TryGetValue(name, out var sound)) { props->sound = sound; props->subsoundIndex = -1; }
                }
                else if (type == Fmod.CB_DESTROYED)
                {
                    Sessions.TryRemove((long)ud, out _);
                    if (!session.Released)
                    {
                        session.Released = true;
                        foreach (var s in session.Sounds.Values) Fmod.FMOD_Sound_Release(s);
                    }
                }
            }
            catch (Exception e) { Trace.Write("fmod cb EXCEPTION " + e);  }
            return Fmod.OK;
        }

        private static readonly object CacheLock = new();
        private static string _cachedId;
        private static Lazy<Dictionary<string, PcmBuffer>> _cached;

        private static Dictionary<string, PcmBuffer> GetDecoded(IntPtr core, CustomSong song)
        {
            Lazy<Dictionary<string, PcmBuffer>> lazy;
            lock (CacheLock)
            {
                if (_cachedId != song.Id || _cached == null)
                {
                    _cachedId = song.Id;
                    _cached = new Lazy<Dictionary<string, PcmBuffer>>(() => DecodeAll(core, song), System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
                }
                lazy = _cached;
            }
            return lazy.Value;
        }

        private static Dictionary<string, PcmBuffer> DecodeAll(IntPtr core, CustomSong song)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var decoded = new Dictionary<string, PcmBuffer>(StringComparer.OrdinalIgnoreCase);
            if (song.IsCon)
            {
                try { foreach (var kv in DecodeMogg(core, song)) decoded[kv.Key] = kv.Value; }
                catch (Exception e) { Plugin.L.LogWarning($"[audio] {song.Ini.Name}: could not decode the .mogg: {e.Message}"); }
            }
            foreach (var (stem, file) in song.Stems)
            {
                try { decoded[stem] = Decode(core, song.ReadFile(file)); }
                catch (Exception e) { Plugin.L.LogWarning($"[audio] {song.Ini.Name}: could not decode {file}: {e.Message}"); }
            }
            Trace.Write($"audio: decoded {decoded.Count} stems of '{song.Ini.Name}' in {sw.ElapsedMilliseconds} ms");
            MeasureShares(song, decoded);
            return decoded;
        }

        /// How much of the song's loudness each game stem carries (0..1), for the current custom song.
        /// Used so that muting a missed part can't silence a chart whose audio is mostly in one file.
        public static volatile Dictionary<string, double> StemShare = new(StringComparer.OrdinalIgnoreCase);

        private static void MeasureShares(CustomSong song, Dictionary<string, PcmBuffer> decoded)
        {
            try
            {
                var energy = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var (gameStem, sources) in StemSources)
                {
                    double e = 0;
                    foreach (var src in sources)
                    {
                        if (!decoded.TryGetValue(src, out var pcm) || pcm?.Samples == null) continue;
                        var a = pcm.Samples;
                        for (int i = 0; i < a.Length; i += 61) { double v = a[i]; e += v * v; }
                    }
                    if (e > 0) energy[gameStem] = e;
                }
                double total = 0;
                foreach (var v in energy.Values) total += v;
                var shares = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                if (total > 0) foreach (var (k, v) in energy) shares[k] = v / total;
                StemShare = shares;
                var parts = new List<string>();
                foreach (var (k, v) in shares) parts.Add($"{k} {v:P0}");
                Plugin.L.LogInfo($"[audio] {song.Ini.Name}: loudness by stem: {string.Join(", ", parts)}");
            }
            catch (Exception e) { Plugin.L.LogWarning("[audio] couldn't measure stems: " + e.Message); }
        }

        public static string StemName(int index)
        {
            return StemEnumNames.TryGetValue((RebirthCommon.Info.SongStem)index, out var n) ? n : null;
        }

        private static PcmBuffer Decode(IntPtr core, byte[] data)
        {
            if (OggOpus.IsOpus(data)) return OggOpus.Decode(data);
            return DecodeWithFmod(core, data);
        }

        private static PcmBuffer DecodeWithFmod(IntPtr core, byte[] data)
        {
            IntPtr sound;
            fixed (byte* p = data)
            {
                var ex = Fmod.CREATESOUNDEXINFO.Create();
                ex.length = (uint)data.Length;
                Fmod.Check(Fmod.FMOD_System_CreateSound(core, p, Fmod.OPENMEMORY | Fmod.CREATESAMPLE | Fmod.ACCURATETIME | Fmod.LOOP_OFF | Fmod.MODE_2D, ref ex, out sound), "decode createSound");
            }
            try
            {
                Fmod.Check(Fmod.FMOD_Sound_GetFormat(sound, out _, out int format, out int channels, out int bits), "getFormat");
                Fmod.FMOD_Sound_GetDefaults(sound, out float freq, out _);
                Fmod.Check(Fmod.FMOD_Sound_GetLength(sound, out uint byteLen, Fmod.TIMEUNIT_PCMBYTES), "getLength");
                Fmod.Check(Fmod.FMOD_Sound_Lock(sound, 0, byteLen, out var p1, out var p2, out uint l1, out uint l2), "lock");
                try
                {
                    int bytesPerSample = Math.Max(1, bits / 8);
                    long samples = ((long)l1 + l2) / bytesPerSample;
                    var pcm = new short[samples];
                    long o = 0;
                    Convert((byte*)p1, l1 / (uint)bytesPerSample, format, pcm, ref o);
                    if (p2 != IntPtr.Zero && l2 > 0) Convert((byte*)p2, l2 / (uint)bytesPerSample, format, pcm, ref o);
                    return new PcmBuffer(pcm, channels, (int)freq);
                }
                finally { Fmod.FMOD_Sound_Unlock(sound, p1, p2, l1, l2); }
            }
            finally { Fmod.FMOD_Sound_Release(sound); }
        }

        /// A Rock Band .mogg is one Ogg Vorbis file with a channel per instrument track; songs.dta says
        /// which channels are which instrument and their pan/volume. Each instrument becomes a stereo stem.
        private static Dictionary<string, PcmBuffer> DecodeMogg(IntPtr core, CustomSong song)
        {
            var result = new Dictionary<string, PcmBuffer>(StringComparer.OrdinalIgnoreCase);
            var mogg = song.ReadMoggOgg(out int start);
            if (mogg == null) return result;
            IntPtr sound;
            fixed (byte* p = mogg)
            {
                var ex = Fmod.CREATESOUNDEXINFO.Create();
                ex.length = (uint)(mogg.Length - start);
                // Decoded whole into an FMOD sample and read through Sound.Lock, the same way as every other
                // custom song: the game's FMOD build doesn't export Sound.readData.
                Fmod.Check(Fmod.FMOD_System_CreateSound(core, p + start, Fmod.OPENMEMORY | Fmod.CREATESAMPLE | Fmod.ACCURATETIME | Fmod.LOOP_OFF | Fmod.MODE_2D, ref ex, out sound), "mogg createSound");
                try
                {
                    Fmod.Check(Fmod.FMOD_Sound_GetFormat(sound, out _, out int format, out int channels, out int bits), "mogg getFormat");
                    Fmod.FMOD_Sound_GetDefaults(sound, out float freq, out _);
                    Fmod.FMOD_Sound_GetLength(sound, out uint lengthFrames, Fmod.TIMEUNIT_PCM);
                    int bps = Math.Max(1, bits / 8);

                    // Which stem each channel feeds, with its left/right gain. songs.dta numbers channels in
                    // the order they're stored; order[] undoes any speaker reordering FMOD does on decode.
                    var map = song.Rb.Channels;
                    var order = ChannelOrder(core, channels);
                    var stemIndex = new int[channels]; var gl = new float[channels]; var gr = new float[channels];
                    var stemNames = new List<string>();
                    for (int c = 0; c < channels; c++)
                    {
                        int src = order != null ? order[c] : c;
                        var info = src < map.Count ? map[src] : new Charts.RbSong.Channel();
                        if (info.Stem == "crowd") { stemIndex[c] = -1; continue; }
                        int si = stemNames.IndexOf(info.Stem);
                        if (si < 0) { si = stemNames.Count; stemNames.Add(info.Stem); }
                        stemIndex[c] = si;
                        float gain = (float)Math.Pow(10, Math.Clamp(info.VolDb, -96, 12) / 20.0);
                        double pan = Math.Clamp(info.Pan, -1, 1);
                        gl[c] = gain * (float)(pan <= 0 ? 1 : 1 - pan);
                        gr[c] = gain * (float)(pan >= 0 ? 1 : 1 + pan);
                    }
                    long cap = Math.Max(1, (long)lengthFrames + 4096);
                    var outs = new short[stemNames.Count][];
                    for (int i = 0; i < outs.Length; i++) outs[i] = new short[cap * 2];

                    Fmod.Check(Fmod.FMOD_Sound_GetLength(sound, out uint byteLen, Fmod.TIMEUNIT_PCMBYTES), "mogg getLength");
                    Fmod.Check(Fmod.FMOD_Sound_Lock(sound, 0, byteLen, out var p1, out var p2, out uint l1, out uint l2), "mogg lock");
                    long frame = 0;
                    try
                    {
                        const int chunkFrames = 16384;
                        var samples = new short[chunkFrames * channels];
                        var acc = new float[stemNames.Count * 2];
                        int frameBytes = channels * bps;
                        foreach (var (basePtr, len) in new[] { (p1, l1), (p2, l2) })
                        {
                            if (basePtr == IntPtr.Zero || len == 0) continue;
                            long partFrames = len / (uint)frameBytes;
                            for (long done = 0; done < partFrames && frame < cap; done += chunkFrames)
                            {
                                int got = (int)Math.Min(chunkFrames, partFrames - done);
                                long o = 0;
                                Convert((byte*)basePtr + done * frameBytes, (uint)(got * channels), format, samples, ref o);
                                for (int f = 0; f < got && frame < cap; f++, frame++)
                                {
                                    Array.Clear(acc, 0, acc.Length);
                                    int bi = f * channels;
                                    for (int c = 0; c < channels; c++)
                                    {
                                        int si = stemIndex[c];
                                        if (si < 0) continue;
                                        float v = samples[bi + c];
                                        acc[si * 2] += v * gl[c]; acc[si * 2 + 1] += v * gr[c];
                                    }
                                    for (int si = 0; si < outs.Length; si++)
                                    {
                                        outs[si][frame * 2] = (short)Math.Clamp(acc[si * 2], short.MinValue, short.MaxValue);
                                        outs[si][frame * 2 + 1] = (short)Math.Clamp(acc[si * 2 + 1], short.MinValue, short.MaxValue);
                                    }
                                }
                            }
                        }
                    }
                    finally { Fmod.FMOD_Sound_Unlock(sound, p1, p2, l1, l2); }
                    for (int i = 0; i < outs.Length; i++)
                    {
                        var a = outs[i];
                        if (frame * 2 < a.Length) Array.Resize(ref a, (int)(frame * 2));
                        result[stemNames[i]] = new PcmBuffer(a, 2, (int)freq);
                    }
                    Plugin.L.LogInfo($"[audio] {song.Ini.Name}: .mogg has {channels} channels at {freq} Hz -> {string.Join(", ", stemNames)}");
                }
                finally { Fmod.FMOD_Sound_Release(sound); }
            }
            return result;
        }

        private static readonly Dictionary<int, int[]> _orders = new();

        /// For 3-8 channel Vorbis, which stored channel each decoded channel is (null = same order).
        /// Found by decoding a tiny file whose channel k plays at k+1 times the volume of channel 0.
        private static int[] ChannelOrder(IntPtr core, int channels)
        {
            if (channels < 3 || channels > 8) return null;
            lock (_orders)
            {
                if (_orders.TryGetValue(channels, out var known)) return known;
                int[] result = null;
                try
                {
                    using var res = typeof(CustomAudio).Assembly.GetManifestResourceStream($"calib.calib{channels}.ogg");
                    if (res == null) throw new InvalidOperationException("calibration file missing");
                    var data = new byte[res.Length];
                    for (int off = 0, r; off < data.Length && (r = res.Read(data, off, data.Length - off)) > 0; off += r) { }
                    var pcm = DecodeWithFmod(core, data);
                    if (pcm.Channels != channels) throw new InvalidOperationException($"decoded {pcm.Channels} channels");
                    var rms = new double[channels];
                    long from = Math.Min(pcm.Frames / 4, 4000), to = Math.Min(pcm.Frames, from + 10000);
                    for (long f = from; f < to; f++) for (int c = 0; c < channels; c++) { double v = pcm.Samples[f * channels + c]; rms[c] += v * v; }
                    var byLoudness = Enumerable.Range(0, channels).OrderBy(c => rms[c]).ToArray(); // quietest = stored channel 0
                    var order = new int[channels];
                    for (int rank = 0; rank < channels; rank++) order[byLoudness[rank]] = rank;
                    bool same = true;
                    for (int c = 0; c < channels; c++) if (order[c] != c) same = false;
                    result = same ? null : order;
                    Plugin.L.LogInfo($"[audio] {channels}-channel Vorbis decodes in {(same ? "stored order" : "order " + string.Join(",", order))}");
                }
                catch (Exception e) { Plugin.L.LogWarning($"[audio] couldn't check {channels}-channel order: {e.Message}"); }
                _orders[channels] = result;
                return result;
            }
        }

        private static void Convert(byte* c, uint samples, int format, short[] dst, ref long o)
        {
            for (uint i = 0; i < samples && o < dst.Length; i++, o++)
                dst[o] = format switch
                {
                    Fmod.FORMAT_PCM16 => ((short*)c)[i],
                    Fmod.FORMAT_PCMFLOAT => (short)Math.Clamp(((float*)c)[i] * 32767f, -32768f, 32767f),
                    Fmod.FORMAT_PCM8 => (short)((c[i] - 128) << 8),
                    Fmod.FORMAT_PCM24 => (short)(c[i * 3 + 1] | (c[i * 3 + 2] << 8)),
                    Fmod.FORMAT_PCM32 => (short)(((int*)c)[i] >> 16),
                    _ => 0,
                };
        }

        private static void Mix(List<PcmBuffer> parts, short* dst, long frames, int rate, long skip)
        {
            for (long f = 0; f < frames; f++)
            {
                int l = 0, r = 0;
                long from = f + skip;
                foreach (var b in parts)
                {
                    long sf = b.Rate == rate ? from : from * b.Rate / rate;
                    if (from < 0 || sf >= b.Frames) continue;
                    if (b.Channels == 1) { int v = b.Samples[sf]; l += v; r += v; }
                    else { l += b.Samples[sf * b.Channels]; r += b.Samples[sf * b.Channels + 1]; }
                }
                dst[f * 2] = (short)Math.Clamp(l, short.MinValue, short.MaxValue);
                dst[f * 2 + 1] = (short)Math.Clamp(r, short.MinValue, short.MaxValue);
            }
        }
    }
}
