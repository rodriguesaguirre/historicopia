using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Instante.Core
{
    /// <summary>Arquivo ou pasta dentro de um snapshot.</summary>
    internal sealed class Entry
    {
        public string Name;
        public bool IsDirectory;
        public FileAttributes Attributes;
        public long ModifiedUtc;   // FILETIME
        public long Size;          // em pastas, soma do conteúdo
        public long FileCount;     // em arquivos, sempre 1
        /// <summary>Arquivo: blocos do conteúdo (ou das listas de blocos, se Indirect). Pasta: um único bloco com a árvore.</summary>
        public Hash256[] Blobs = new Hash256[0];
        public bool Indirect;

        // Só na memória: diferenças ainda não gravadas em árvore, e quando o item foi excluído.
        public OverlayNode Overlay;
        public DateTime? DeletedUtc;

        public Entry Clone() => (Entry)MemberwiseClone();

        public DateTime Modified => DateTime.FromFileTimeUtc(ModifiedUtc).ToLocalTime();

        public bool SameContent(Entry o) =>
            IsDirectory == o.IsDirectory && Size == o.Size && Indirect == o.Indirect && Blobs.SequenceEqual(o.Blobs);
    }

    /// <summary>Conteúdo de uma pasta em um snapshot.</summary>
    internal static class Tree
    {
        public static void CheckName(string name)
        {
            if (name.Length == 0 || name == "." || name == ".." || name.IndexOfAny(new[] { '\\', '/', ':' }) >= 0)
                throw new InvalidDataException(L.T("Nome de arquivo inválido no backup: ", "Invalid file name in the backup: ") + name);
        }

        public static byte[] Serialize(List<Entry> entries)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write((byte)1);
                w.Write(entries.Count);
                foreach (var e in entries)
                {
                    w.Write((byte)((e.IsDirectory ? 1 : 0) | (e.Indirect ? 2 : 0)));
                    w.Write(e.Name);
                    w.Write((int)e.Attributes);
                    w.Write(e.ModifiedUtc);
                    w.Write(e.Size);
                    w.Write(e.FileCount);
                    w.Write(e.Blobs.Length);
                    foreach (var h in e.Blobs) h.Write(w);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        public static List<Entry> Deserialize(byte[] data, bool isRoot)
        {
            using (var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
            {
                if (r.ReadByte() != 1) throw new InvalidDataException(L.T("Versão de pasta desconhecida.", "Unknown folder version."));
                int n = r.ReadInt32();
                var list = new List<Entry>();
                for (int i = 0; i < n; i++)
                {
                    byte flags = r.ReadByte();
                    var e = new Entry
                    {
                        IsDirectory = (flags & 1) != 0,
                        Indirect = (flags & 2) != 0,
                        Name = r.ReadString(),
                        Attributes = (FileAttributes)r.ReadInt32(),
                        ModifiedUtc = r.ReadInt64(),
                        Size = r.ReadInt64(),
                        FileCount = r.ReadInt64()
                    };
                    // Um backup adulterado não pode fazer a restauração escrever fora da pasta escolhida.
                    if (!isRoot) CheckName(e.Name);
                    int blobs = r.ReadInt32();
                    if (blobs < 0 || (long)blobs * Hash256.Size > data.Length) throw new InvalidDataException(L.T("Pasta corrompida no backup.", "Corrupted folder in the backup."));
                    e.Blobs = new Hash256[blobs];
                    for (int j = 0; j < blobs; j++) e.Blobs[j] = Hash256.Read(r);
                    list.Add(e);
                }
                return list;
            }
        }
    }

    /// <summary>Um ponto na linha do tempo.</summary>
    internal sealed class Snapshot
    {
        public string Id;          // nome do arquivo, sem extensão
        public DateTime TimeUtc;
        public Hash256 Root;
        public long Files, Bytes;
        public long NewFiles, ChangedFiles, DeletedFiles;
        public long StoredBytes;   // quanto este snapshot acrescentou ao destino
        public long Warnings;
        /// <summary>Pedido pelo usuário: só sai se ele mesmo excluir.</summary>
        public bool Manual;

        public DateTime Time => TimeUtc.ToLocalTime();
        public bool HasChanges => NewFiles + ChangedFiles + DeletedFiles > 0;

        public byte[] Serialize()
        {
            var kv = new KeyValues();
            kv.Set("time", TimeUtc.ToString("o", CultureInfo.InvariantCulture));
            kv.Set("root", Root.ToString());
            kv.Set("files", Files); kv.Set("bytes", Bytes);
            kv.Set("new", NewFiles); kv.Set("changed", ChangedFiles); kv.Set("deleted", DeletedFiles);
            kv.Set("stored", StoredBytes); kv.Set("warnings", Warnings);
            kv.Set("manual", Manual ? 1 : 0);
            return Encoding.UTF8.GetBytes(kv.ToString());
        }

        public static Snapshot Parse(string id, byte[] data)
        {
            var kv = KeyValues.Parse(Encoding.UTF8.GetString(data));
            return new Snapshot
            {
                Id = id,
                TimeUtc = DateTime.Parse(kv.Get("time"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                Root = Hash256.Parse(kv.Get("root")),
                Files = kv.GetLong("files"), Bytes = kv.GetLong("bytes"),
                NewFiles = kv.GetLong("new"), ChangedFiles = kv.GetLong("changed"), DeletedFiles = kv.GetLong("deleted"),
                StoredBytes = kv.GetLong("stored"), Warnings = kv.GetLong("warnings"),
                Manual = kv.GetLong("manual") == 1
            };
        }
    }

    /// <summary>Texto simples "chave=valor", com chaves repetíveis. Leve e fácil de inspecionar.</summary>
    internal sealed class KeyValues
    {
        private readonly List<KeyValuePair<string, string>> items = new List<KeyValuePair<string, string>>();

        public void Add(string key, string value) =>
            items.Add(new KeyValuePair<string, string>(key, (value ?? "").Replace("\r", " ").Replace("\n", " ")));
        public void Set(string key, string value) { items.RemoveAll(i => i.Key == key); Add(key, value); }
        public void Set(string key, long value) => Set(key, value.ToString(CultureInfo.InvariantCulture));
        public void Remove(string key) => items.RemoveAll(i => i.Key == key);
        public string Get(string key) => items.FirstOrDefault(i => i.Key == key).Value;
        public IEnumerable<string> GetAll(string key) => items.Where(i => i.Key == key).Select(i => i.Value);
        public long GetLong(string key, long fallback = 0) =>
            long.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : fallback;

        /// <summary>Aviso de limite de espaço de qualquer um dos destinos, ou null.</summary>
        public string SpaceWarning() => items.FirstOrDefault(i => i.Key.StartsWith("spacewarning-", StringComparison.Ordinal) && i.Value.Length > 0).Value;

        public static KeyValues Parse(string text)
        {
            var kv = new KeyValues();
            foreach (var line in text.Split('\n'))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) kv.Add(line.Substring(0, eq), line.Substring(eq + 1).TrimEnd('\r'));
            }
            return kv;
        }

        public override string ToString() => string.Concat(items.Select(i => i.Key + "=" + i.Value + "\r\n"));
    }
}
