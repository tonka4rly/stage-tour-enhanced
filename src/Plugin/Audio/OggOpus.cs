using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace StageTourEnhanced.Audio
{
    internal static unsafe class OggOpus
    {
        [DllImport("opus", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr opus_decoder_create(int fs, int channels, out int error);
        [DllImport("opus", CallingConvention = CallingConvention.Cdecl)] private static extern int opus_decode(IntPtr st, byte* data, int len, short* pcm, int frameSize, int decodeFec);
        [DllImport("opus", CallingConvention = CallingConvention.Cdecl)] private static extern void opus_decoder_destroy(IntPtr st);

        internal static IntPtr Resolver(string name, System.Reflection.Assembly asm, DllImportSearchPath? path) =>
            NativeLibs.Resolve(name, BepInEx.Paths.GameDataPath);

        public static bool IsOpus(byte[] data) =>
            data.Length > 36 && data[0] == 'O' && data[1] == 'g' && data[2] == 'g' && data[3] == 'S'
            && System.Text.Encoding.ASCII.GetString(data, 28, 8) == "OpusHead";

        public static PcmBuffer Decode(byte[] data)
        {
            var packets = ReadPackets(data);
            if (packets.Count < 2) throw new InvalidDataException("Opus stream has no audio packets");
            var head = packets[0];
            int channels = head[9];
            int preSkip = head[10] | (head[11] << 8);
            int mapping = head.Length > 18 ? head[18] : 0;
            if (mapping != 0 || channels < 1 || channels > 2) throw new NotSupportedException($"Opus mapping family {mapping} / {channels} channels not supported");

            var dec = opus_decoder_create(48000, channels, out int err);
            if (err != 0 || dec == IntPtr.Zero) throw new InvalidOperationException($"opus_decoder_create failed ({err})");
            var outList = new List<short[]>();
            long total = 0;
            var frame = new short[5760 * channels];
            try
            {
                for (int i = 2; i < packets.Count; i++)
                {
                    var pkt = packets[i];
                    int n;
                    fixed (byte* p = pkt) fixed (short* o = frame) n = opus_decode(dec, p, pkt.Length, o, 5760, 0);
                    if (n <= 0) continue;
                    var chunk = new short[n * channels];
                    Array.Copy(frame, chunk, chunk.Length);
                    outList.Add(chunk); total += chunk.Length;
                }
            }
            finally { opus_decoder_destroy(dec); }

            long skip = Math.Min((long)preSkip * channels, total);
            var pcm = new short[total - skip];
            long pos = 0, src = 0;
            foreach (var c in outList)
            {
                for (int k = 0; k < c.Length; k++, src++)
                    if (src >= skip) pcm[pos++] = c[k];
            }
            return new PcmBuffer(pcm, channels, 48000);
        }

        private static List<byte[]> ReadPackets(byte[] d)
        {
            var packets = new List<byte[]>();
            var current = new MemoryStream();
            int p = 0;
            while (p + 27 <= d.Length)
            {
                if (d[p] != 'O' || d[p + 1] != 'g' || d[p + 2] != 'g' || d[p + 3] != 'S') { p++; continue; }
                int nSeg = d[p + 26];
                int segTable = p + 27;
                int body = segTable + nSeg;
                if (body > d.Length) break;
                int q = body;
                for (int s = 0; s < nSeg; s++)
                {
                    int len = d[segTable + s];
                    if (q + len > d.Length) { len = d.Length - q; }
                    current.Write(d, q, len);
                    q += len;
                    if (d[segTable + s] < 255) { packets.Add(current.ToArray()); current.SetLength(0); }
                }
                p = q;
            }
            return packets;
        }
    }

    internal sealed class PcmBuffer
    {
        public short[] Samples; public int Channels; public int Rate;
        public PcmBuffer(short[] s, int ch, int rate) { Samples = s; Channels = ch; Rate = rate; }
        public long Frames => Samples.Length / Channels;
    }
}
