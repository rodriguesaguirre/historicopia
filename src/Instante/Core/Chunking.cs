using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Instante.Core
{
    /// <summary>SHA-256 como chave de dicionário compacta.</summary>
    internal struct Hash256 : IEquatable<Hash256>
    {
        public const int Size = 32;
        private ulong a, b, c, d;

        [ThreadStatic] private static SHA256 sha;

        public static Hash256 Compute(byte[] data, int offset, int count)
        {
            if (sha == null) sha = new SHA256Cng();
            return FromBytes(sha.ComputeHash(data, offset, count), 0);
        }

        public static Hash256 FromBytes(byte[] x, int o) => new Hash256
        {
            a = BitConverter.ToUInt64(x, o),
            b = BitConverter.ToUInt64(x, o + 8),
            c = BitConverter.ToUInt64(x, o + 16),
            d = BitConverter.ToUInt64(x, o + 24)
        };

        public static Hash256 Read(BinaryReader r) => new Hash256
        {
            a = r.ReadUInt64(), b = r.ReadUInt64(), c = r.ReadUInt64(), d = r.ReadUInt64()
        };

        public void Write(BinaryWriter w) { w.Write(a); w.Write(b); w.Write(c); w.Write(d); }

        public ulong Prefix => a;
        public bool Equals(Hash256 o) => a == o.a && b == o.b && c == o.c && d == o.d;
        public override bool Equals(object o) => o is Hash256 h && Equals(h);
        public override int GetHashCode() => (int)a;
        public override string ToString() => a.ToString("x16") + b.ToString("x16") + c.ToString("x16") + d.ToString("x16");

        public static Hash256 Parse(string s) => new Hash256
        {
            a = Convert.ToUInt64(s.Substring(0, 16), 16),
            b = Convert.ToUInt64(s.Substring(16, 16), 16),
            c = Convert.ToUInt64(s.Substring(32, 16), 16),
            d = Convert.ToUInt64(s.Substring(48, 16), 16)
        };
    }

    /// <summary>
    /// Divide o conteúdo em blocos cujos limites dependem do próprio conteúdo. Assim, inserir ou alterar
    /// um trecho muda só os blocos vizinhos e o resto do arquivo é reaproveitado (é isso que gera o delta).
    /// </summary>
    internal static class Chunker
    {
        // Alterar estes valores não corrompe backups antigos, mas faz tudo ser regravado uma vez.
        public const int Min = 64 * 1024;
        public const int Avg = 256 * 1024;
        public const int Max = 1024 * 1024;
        private const ulong MaskHard = 0xFFFFF00000000000; // 20 bits, antes da média
        private const ulong MaskEasy = 0xFFFF000000000000; // 16 bits, depois da média

        private static readonly ulong[] Gear = MakeGear();

        private static ulong[] MakeGear()
        {
            var t = new ulong[256];
            ulong s = 0x496E7374616E7465;
            for (int i = 0; i < t.Length; i++)
            {
                s += 0x9E3779B97F4A7C15;
                ulong z = s;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
                t[i] = z ^ (z >> 31);
            }
            return t;
        }

        /// <summary>Tamanho do próximo bloco em <paramref name="buf"/> a partir de <paramref name="start"/>.</summary>
        public static unsafe int NextCut(byte[] buf, int start, int available)
        {
            if (available <= Min) return available;
            int end = Math.Min(available, Max), mid = Math.Min(end, Avg), i = Min;
            ulong h = 0;
            fixed (byte* p0 = buf)
            fixed (ulong* gear = Gear)
            {
                byte* p = p0 + start;
                for (; i < mid; i++)
                {
                    h = (h << 1) + gear[p[i]];
                    if ((h & MaskHard) == 0) return i + 1;
                }
                for (; i < end; i++)
                {
                    h = (h << 1) + gear[p[i]];
                    if ((h & MaskEasy) == 0) return i + 1;
                }
            }
            return end;
        }

        /// <summary>Lê o fluxo inteiro e entrega cada bloco (buffer, início, tamanho). Devolve o total lido.</summary>
        public static long Split(Stream s, byte[] buf, Action<byte[], int, int> onChunk)
        {
            long total = 0;
            int start = 0, filled = 0;
            bool eof = false;
            while (true)
            {
                if (!eof && filled - start < Max)
                {
                    Buffer.BlockCopy(buf, start, buf, 0, filled - start);
                    filled -= start;
                    start = 0;
                    while (filled < buf.Length)
                    {
                        int n = s.Read(buf, filled, buf.Length - filled);
                        if (n == 0) { eof = true; break; }
                        filled += n;
                        total += n;
                    }
                }
                if (filled == start) return total;
                int len = NextCut(buf, start, filled - start);
                onChunk(buf, start, len);
                start += len;
            }
        }
    }

    internal static class Compression
    {
        private const int Sample = 32 * 1024;

        /// <summary>Comprime se valer a pena. O primeiro byte diz o formato: 0 = puro, 1 = Deflate.</summary>
        public static byte[] Pack(byte[] data, int offset, int count)
        {
            // Fotos, vídeos e zips não encolhem: uma amostra evita gastar CPU à toa.
            bool worthIt = count <= Sample || Deflate(data, offset + (count - Sample) / 2, Sample, CompressionLevel.Fastest).Length < Sample * 0.96;
            if (worthIt)
            {
                var packed = Deflate(data, offset, count, CompressionLevel.Optimal);
                if (packed.Length <= count) return packed;
            }
            var raw = new byte[count + 1];
            Buffer.BlockCopy(data, offset, raw, 1, count);
            return raw;
        }

        private static byte[] Deflate(byte[] data, int offset, int count, CompressionLevel level)
        {
            using (var ms = new MemoryStream(count / 2 + 16))
            {
                ms.WriteByte(1);
                using (var z = new DeflateStream(ms, level, true)) z.Write(data, offset, count);
                return ms.ToArray();
            }
        }

        public static byte[] Unpack(byte[] packed, int rawLength)
        {
            var raw = new byte[rawLength];
            if (packed.Length > 0 && packed[0] == 0)
            {
                if (packed.Length - 1 != rawLength) throw new InvalidDataException(L.T("Bloco com tamanho incorreto.", "Block has the wrong size."));
                Buffer.BlockCopy(packed, 1, raw, 0, rawLength);
                return raw;
            }
            using (var z = new DeflateStream(new MemoryStream(packed, 1, packed.Length - 1), CompressionMode.Decompress))
            {
                int got = 0, n;
                while (got < rawLength && (n = z.Read(raw, got, rawLength - got)) > 0) got += n;
                if (got != rawLength) throw new InvalidDataException(L.T("Bloco incompleto.", "Incomplete block."));
            }
            return raw;
        }
    }
}
