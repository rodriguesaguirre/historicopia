using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Instante.Core
{
    internal sealed class RepositoryBusyException : IOException
    {
        public RepositoryBusyException() : base(L.T("Outro backup já está em andamento neste destino.", "Another backup is already running at this destination.")) { }
    }

    /// <summary>O backup passou a ser continuado por outro computador (ou reinstalação), talvez com as pastas em outros caminhos.</summary>
    internal sealed class Adoption
    {
        public string Id, Computer;
        public DateTime TimeUtc;       // os registros anteriores usam os caminhos antigos
        public List<KeyValuePair<string, string>> Moves = new List<KeyValuePair<string, string>>();
    }

    /// <summary>Mudou o computador que grava neste backup desde que ele foi aberto aqui: é preciso abrir de novo.</summary>
    internal sealed class RepositoryChangedException : IOException
    {
        public RepositoryChangedException() : base(L.T("Este backup passou a ser usado por outro computador.", "This backup is now used by another computer.")) { }
    }

    /// <summary>
    /// Destino do backup. Estrutura em disco:
    ///   instante.id        identificação, versão do formato e mudanças de computador
    ///   settings.txt       período, limite e exclusões em uso, para uma recuperação em outro computador
    ///   packs\xx\*.pack    blocos comprimidos; "d-" guarda conteúdo, "m-" guarda pastas e listas
    ///   index\*.idx        onde está cada bloco
    ///   snapshots\*.snap   um arquivo pequeno por ponto de referência (a árvore completa naquele momento)
    ///   changes\*.log      diário: cada alteração entre os pontos de referência, um arquivo por dia
    /// Nada é alterado no lugar: grava-se pacote, depois índice, depois snapshot. Uma queda no meio
    /// deixa no máximo arquivos sem uso, que a limpeza remove.
    /// </summary>
    internal sealed class Repository : IDisposable
    {
        public const string MarkerFile = "instante.id";
        private const int PackTarget = 32 * 1024 * 1024;
        private const int SmallPack = 4 * 1024 * 1024;
        private const int SmallPackLimit = 24;
        private const long IndexFlushBytes = 512L * 1024 * 1024;
        private const uint PackMagic = 0x314B5049, IndexMagic = 0x31584449, CommitMagic = 0x31544D43; // "IPK1", "IDX1", "CMT1"

        private struct Location { public int Pack; public int Offset, Length, RawLength; }
        private struct PackedBlob { public Hash256 Hash; public int Offset, Length, RawLength; }

        private sealed class PackWriter
        {
            public string Name, TempPath;
            public FileStream Stream;
            public int Number;
            public readonly List<PackedBlob> Blobs = new List<PackedBlob>();
        }

        public string Root { get; }
        public string Id { get; private set; }
        public long BytesWritten { get; private set; }

        private readonly string cacheDir; // só para destinos de rede
        private Dictionary<Hash256, Location> index = new Dictionary<Hash256, Location>();
        private List<string> packNames = new List<string>();
        private readonly Dictionary<string, List<PackedBlob>> pending = new Dictionary<string, List<PackedBlob>>();
        private long pendingBytes;
        private bool collecting;
        private HashSet<string> lostPacks = new HashSet<string>();
        private PackWriter dataWriter, metaWriter;
        private FileStream lockFile;
        private HashSet<string> loadedIndexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Snapshot> snapshotCache = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> checkedJournals = new Dictionary<string, long>();
        private long format;
        private readonly Dictionary<string, FileStream> open = new Dictionary<string, FileStream>();
        private readonly object gate = new object();

        private Repository(string root, string cacheRoot, bool forceCache)
        {
            Root = root;
            var kv = KeyValues.Parse(File.ReadAllText(FileSystem.Long(Path.Combine(root, MarkerFile))));
            format = kv.GetLong("format");
            if (format < 1 || format > 3) throw new InvalidDataException(L.T("Este backup foi criado por uma versão mais nova do programa.", "This backup was created by a newer version of the program."));
            Id = Guid.Parse(kv.Get("id")).ToString("N");
            Adoptions = ParseAdoptions(kv);
            if (cacheRoot != null && (forceCache || FileSystem.IsNetworkPath(root))) cacheDir = Path.Combine(cacheRoot, Id);
        }

        public static bool Exists(string root) => File.Exists(FileSystem.Long(Path.Combine(root, MarkerFile)));

        public static Repository Open(string root, string cacheRoot = null, bool forceCache = false)
        {
            var r = new Repository(root, cacheRoot, forceCache);
            r.LoadIndex();
            return r;
        }

        public static void Create(string root)
        {
            foreach (var d in new[] { "packs", "index", "snapshots", "changes" })
                Directory.CreateDirectory(FileSystem.Long(Path.Combine(root, d)));
            FileSystem.WriteAtomic(Path.Combine(root, MarkerFile),
                Marker(Guid.NewGuid().ToString("N")));
        }

        private static byte[] Marker(string id) => Encoding.UTF8.GetBytes("format=2\r\nid=" + id + "\r\n");

        // ---------------------------------------------------------------- mudanças de computador

        public List<Adoption> Adoptions { get; private set; }

        private static List<Adoption> ParseAdoptions(KeyValues kv)
        {
            var list = kv.GetAll("adoption").Select(a => a.Split('|')).Select(p => new Adoption
            {
                Id = p[0], TimeUtc = new DateTime(long.Parse(p[1], CultureInfo.InvariantCulture), DateTimeKind.Utc), Computer = p[2]
            }).OrderBy(a => a.TimeUtc).ToList();
            foreach (var p in kv.GetAll("move").Select(m => m.Split('|')))
                list.First(a => a.Id == p[0]).Moves.Add(new KeyValuePair<string, string>(p[1], p[2]));
            return list;
        }

        /// <summary>Muda quando o backup é trocado por outro ou passa a outro computador.</summary>
        public string Stamp => Id + LastAdoption(Adoptions);
        public static string ReadStamp(string root)
        {
            var kv = KeyValues.Parse(File.ReadAllText(FileSystem.Long(Path.Combine(root, MarkerFile))));
            return Guid.Parse(kv.Get("id")).ToString("N") + LastAdoption(ParseAdoptions(kv));
        }
        private static string LastAdoption(List<Adoption> list) => list.LastOrDefault()?.Id ?? "";

        /// <summary>Versões do programa que não conhecem estas mudanças passam a recusar o backup.</summary>
        public void SetAdoptions(IEnumerable<Adoption> adoptions)
        {
            if (lockFile == null) throw new InvalidOperationException(L.T("Gravação sem trava.", "Write without a lock."));
            var list = adoptions.OrderBy(a => a.TimeUtc).ToList();
            var kv = new KeyValues();
            kv.Set("format", 3);
            kv.Set("id", Id);
            foreach (var a in list)
            {
                kv.Add("adoption", a.Id + "|" + a.TimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + a.Computer);
                foreach (var m in a.Moves) kv.Add("move", a.Id + "|" + m.Key + "|" + m.Value);
            }
            Directory.CreateDirectory(FileSystem.Long(JournalDir));
            FileSystem.WriteAtomic(Path.Combine(Root, MarkerFile), Encoding.UTF8.GetBytes(kv.ToString()));
            format = 3;
            Adoptions = list;
        }

        /// <summary>O caminho atual de uma pasta monitorada registrada em "utc".</summary>
        private string CurrentRoot(string name, DateTime utc)
        {
            foreach (var a in Adoptions)
            {
                if (utc >= a.TimeUtc) continue;
                foreach (var m in a.Moves)
                    if (string.Equals(m.Key, name, StringComparison.OrdinalIgnoreCase)) { name = m.Value; break; }
            }
            return name;
        }

        private string SettingsFile => FileSystem.Long(Path.Combine(Root, "settings.txt"));

        public KeyValues ReadSettings() => File.Exists(SettingsFile) ? KeyValues.Parse(File.ReadAllText(SettingsFile)) : new KeyValues();

        /// <summary>Deixa no backup o que um computador novo precisa saber para não apagar nem copiar o que não deve.</summary>
        public void SaveSettings(Config config, long limit)
        {
            var kv = new KeyValues();
            kv.Set("months", config.Retention.Months);
            kv.Set("limit", limit);
            foreach (var e in config.Exclusions) kv.Add("exclude", e);
            if (ReadSettings().ToString() != kv.ToString()) FileSystem.WriteAtomic(Path.Combine(Root, "settings.txt"), Encoding.UTF8.GetBytes(kv.ToString()));
        }

        public static string ReadId(string root) =>
            Guid.Parse(KeyValues.Parse(File.ReadAllText(FileSystem.Long(Path.Combine(root, MarkerFile)))).Get("id")).ToString("N");

        /// <summary>Garante um único escritor, inclusive entre computadores. O Windows solta a trava se o processo morrer.</summary>
        /// <remarks>quick: para gravações pequenas e frequentes; não relê o índice se ele não mudou nem procura pacotes perdidos.</remarks>
        public void Lock(bool quick = false)
        {
            try
            {
                lockFile = new FileStream(FileSystem.Long(Path.Combine(Root, "lock")), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException e) when ((e.HResult & 0xFFFF) == 32 || (e.HResult & 0xFFFF) == 33) { throw new RepositoryBusyException(); }
            if (ReadStamp(Root) != Stamp)
            {
                lockFile.Dispose();
                lockFile = null;
                throw new RepositoryChangedException();
            }
            // O índice pode ter mudado entre a abertura e a trava.
            if (!quick || !loadedIndexes.SetEquals(Files(IndexDir, "*.idx").Select(Path.GetFileName))) LoadIndex();
            if (quick) return;
            ForgetMissingPacks();
            foreach (var tmp in Directory.GetFiles(FileSystem.Long(Path.Combine(Root, "packs")), "*.tmp")) FileSystem.TryDelete(tmp);
        }

        public void Unlock()
        {
            lock (gate)
            {
                Flush();
                lockFile?.Dispose();
                lockFile = null;
            }
        }

        // ---------------------------------------------------------------- índice

        private string PackPath(string name) => Path.Combine(Root, "packs", name.Substring(2, 2), name + ".pack");
        private string IndexDir => Path.Combine(Root, "index");
        private string SnapshotDir => Path.Combine(Root, "snapshots");

        private static string[] Files(string dir, string pattern) =>
            Directory.GetFiles(FileSystem.Long(dir), pattern, SearchOption.AllDirectories);

        public void LoadIndex()
        {
            lock (gate)
            {
                CloseStreams();
                for (int attempt = 0; ; attempt++)
                {
                    index = new Dictionary<Hash256, Location>();
                    packNames = new List<string>();
                    loadedIndexes.Clear();
                    bool damaged = false;
                    try
                    {
                        foreach (var f in Files(IndexDir, "*.idx"))
                        {
                            loadedIndexes.Add(Path.GetFileName(f));
                            try { ParseIndex(ReadImmutable("index", Path.GetFileName(f), f)); }
                            catch (InvalidDataException) { damaged = true; }
                            catch (EndOfStreamException) { damaged = true; }
                        }
                    }
                    // Outra máquina pode ter consolidado o índice durante a leitura: recomeça.
                    catch (FileNotFoundException) when (attempt < 3) { continue; }
                    if (damaged) LoadFromPacks();
                    return;
                }
            }
        }

        /// <summary>Se um pacote sumiu do destino, esquece seus blocos: os arquivos atuais serão gravados de novo.</summary>
        private void ForgetMissingPacks()
        {
            var present = new HashSet<string>(Files(Path.Combine(Root, "packs"), "*.pack").Select(Path.GetFileNameWithoutExtension));
            lostPacks = new HashSet<string>(packNames.Where(p => !present.Contains(p)));
            if (lostPacks.Count == 0) return;
            // Regrava o índice sem eles; senão, um índice antigo poderia continuar apontando para o pacote perdido.
            LoadIndex();
            var old = Files(IndexDir, "*.idx");
            WriteIndex(GroupByPack(index));
            foreach (var f in old) File.Delete(f);
            LoadIndex();
        }

        private Dictionary<string, List<PackedBlob>> GroupByPack(IEnumerable<KeyValuePair<Hash256, Location>> blobs)
        {
            var content = new Dictionary<string, List<PackedBlob>>();
            foreach (var kv in blobs)
            {
                string pack = packNames[kv.Value.Pack];
                if (!content.TryGetValue(pack, out var l)) content[pack] = l = new List<PackedBlob>();
                l.Add(new PackedBlob { Hash = kv.Key, Offset = kv.Value.Offset, Length = kv.Value.Length, RawLength = kv.Value.RawLength });
            }
            return content;
        }

        private void ParseIndex(byte[] data)
        {
            if (data.Length < 40) throw new InvalidDataException(L.T("Índice incompleto.", "Incomplete index."));
            int body = data.Length - Hash256.Size;
            if (!Hash256.Compute(data, 0, body).Equals(Hash256.FromBytes(data, body))) throw new InvalidDataException(L.T("Índice corrompido.", "Corrupted index."));
            using (var r = new BinaryReader(new MemoryStream(data, 0, body), Encoding.UTF8))
            {
                if (r.ReadUInt32() != IndexMagic) throw new InvalidDataException(L.T("Índice inválido.", "Invalid index."));
                int packs = r.ReadInt32();
                for (int p = 0; p < packs; p++) RegisterPack(r.ReadString(), ReadBlobTable(r));
            }
        }

        private void RegisterPack(string name, List<PackedBlob> blobs)
        {
            if (lostPacks.Contains(name)) return;
            int number = packNames.Count;
            packNames.Add(name);
            foreach (var b in blobs)
                index[b.Hash] = new Location { Pack = number, Offset = b.Offset, Length = b.Length, RawLength = b.RawLength };
        }

        private static void WriteBlobTable(BinaryWriter w, List<PackedBlob> blobs)
        {
            w.Write(blobs.Count);
            foreach (var b in blobs) { b.Hash.Write(w); w.Write(b.Offset); w.Write(b.Length); w.Write(b.RawLength); }
        }

        private static List<PackedBlob> ReadBlobTable(BinaryReader r)
        {
            int n = r.ReadInt32();
            var list = new List<PackedBlob>();
            for (int i = 0; i < n; i++)
                list.Add(new PackedBlob { Hash = Hash256.Read(r), Offset = r.ReadInt32(), Length = r.ReadInt32(), RawLength = r.ReadInt32() });
            return list;
        }

        /// <summary>Plano B se um índice se perder: cada pacote termina com a tabela do que contém.</summary>
        private void LoadFromPacks()
        {
            var known = new HashSet<string>(packNames);
            foreach (var f in Files(Path.Combine(Root, "packs"), "*.pack"))
            {
                string name = Path.GetFileNameWithoutExtension(f);
                if (known.Contains(name)) continue;
                try
                {
                    using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    using (var r = new BinaryReader(fs))
                    {
                        if (fs.Length < 12) continue;
                        fs.Position = fs.Length - 8;
                        int table = r.ReadInt32();
                        if (r.ReadUInt32() != PackMagic || table < 0 || table > fs.Length - 8) continue;
                        fs.Position = table;
                        RegisterPack(name, ReadBlobTable(r));
                    }
                }
                catch (IOException) { }
            }
        }

        private void FlushIndex()
        {
            if (pending.Count == 0) return;
            WriteIndex(pending);
            pending.Clear();
            pendingBytes = 0;
        }

        private void WriteIndex(Dictionary<string, List<PackedBlob>> packs)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(IndexMagic);
                w.Write(packs.Count);
                foreach (var p in packs) { w.Write(p.Key); WriteBlobTable(w, p.Value); }
                w.Flush();
                Hash256.Compute(ms.GetBuffer(), 0, (int)ms.Length).Write(w);
                w.Flush();
                BytesWritten += ms.Length;
                string name = Guid.NewGuid().ToString("N") + ".idx";
                FileSystem.WriteAtomic(Path.Combine(IndexDir, name), ms.ToArray());
                loadedIndexes.Add(name);
            }
        }

        // ---------------------------------------------------------------- gravação

        public bool Contains(Hash256 h) { lock (gate) return index.ContainsKey(h); }

        /// <summary>Grava o bloco se ele ainda não existir no destino.</summary>
        public Hash256 Store(byte[] data, int offset, int count, bool meta)
        {
            var hash = Hash256.Compute(data, offset, count);
            lock (gate)
            {
                if (!index.ContainsKey(hash)) Append(hash, Compression.Pack(data, offset, count), count, meta);
            }
            return hash;
        }

        private void Append(Hash256 hash, byte[] packed, int rawLength, bool meta)
        {
            if (lockFile == null) throw new InvalidOperationException(L.T("Gravação sem trava.", "Write without a lock."));
            var w = meta ? metaWriter : dataWriter;
            if (w == null)
            {
                string name = (meta ? "m-" : "d-") + Guid.NewGuid().ToString("N");
                w = new PackWriter { Name = name, TempPath = Path.Combine(Root, "packs", name + ".tmp"), Number = packNames.Count };
                w.Stream = new FileStream(FileSystem.Long(w.TempPath), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 256 * 1024);
                w.Stream.Write(BitConverter.GetBytes(PackMagic), 0, 4);
                packNames.Add(name);
                if (meta) metaWriter = w; else dataWriter = w;
            }
            var b = new PackedBlob { Hash = hash, Offset = (int)w.Stream.Position, Length = packed.Length, RawLength = rawLength };
            w.Stream.Write(packed, 0, packed.Length);
            w.Blobs.Add(b);
            index[hash] = new Location { Pack = w.Number, Offset = b.Offset, Length = b.Length, RawLength = b.RawLength };
            if (w.Stream.Position >= PackTarget)
            {
                FinishPack(ref w, meta);
                // Salva o índice de tempos em tempos para um primeiro backup longo poder ser retomado.
                if (pendingBytes >= IndexFlushBytes && !collecting) FlushIndex();
            }
        }

        private void FinishPack(ref PackWriter w, bool meta)
        {
            if (w == null) return;
            using (var bw = new BinaryWriter(w.Stream))
            {
                int table = (int)w.Stream.Position;
                WriteBlobTable(bw, w.Blobs);
                bw.Write(table);
                bw.Write(PackMagic);
                bw.Flush();
                w.Stream.Flush(true);
                BytesWritten += w.Stream.Length;
                pendingBytes += w.Stream.Length;
            }
            string final = PackPath(w.Name);
            Directory.CreateDirectory(FileSystem.Long(Path.GetDirectoryName(final)));
            FileSystem.MoveReplace(w.TempPath, final);
            pending[w.Name] = w.Blobs;
            if (meta) metaWriter = null; else dataWriter = null;
            w = null;
        }

        /// <summary>Torna duráveis todos os blocos gravados até aqui.</summary>
        public void Flush()
        {
            lock (gate)
            {
                var w = dataWriter; FinishPack(ref w, false);
                w = metaWriter; FinishPack(ref w, true);
                FlushIndex();
            }
        }

        // ---------------------------------------------------------------- leitura

        /// <summary>Lê um bloco e confere o SHA-256.</summary>
        public byte[] Read(Hash256 hash) => Read(hash, out _);

        private byte[] Read(Hash256 hash, out byte[] packed)
        {
            lock (gate)
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (!index.TryGetValue(hash, out var loc)) throw new FileNotFoundException(L.T("Bloco ausente no backup: ", "Block missing from the backup: ") + hash);
                        try
                        {
                            packed = ReadPacked(loc);
                            var raw = Compression.Unpack(packed, loc.RawLength);
                            if (!Hash256.Compute(raw, 0, raw.Length).Equals(hash)) throw new InvalidDataException(L.T("Bloco corrompido no backup: ", "Corrupted block in the backup: ") + hash);
                            return raw;
                        }
                        catch (InvalidDataException) when (attempt == 0 && EvictFromCache(packNames[loc.Pack])) { }
                    }
                    catch (IOException e) when (attempt == 0 && lockFile == null && (e is FileNotFoundException || e is DirectoryNotFoundException))
                    {
                        LoadIndex(); // a limpeza reorganizou os pacotes enquanto navegávamos
                    }
                }
            }
        }

        private byte[] ReadPacked(Location loc)
        {
            string name = packNames[loc.Pack];
            FileStream fs;
            if (dataWriter?.Name == name) fs = dataWriter.Stream;
            else if (metaWriter?.Name == name) fs = metaWriter.Stream;
            else if (!open.TryGetValue(name, out fs))
            {
                string path = FileSystem.Long(PackPath(name));
                if (cacheDir != null && name[0] == 'm') path = EnsureCached("packs", name + ".pack", path) ?? path;
                if (open.Count >= 16) CloseStreams();
                fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024);
                open[name] = fs;
            }
            long back = fs.Position;
            var packed = new byte[loc.Length];
            fs.Position = loc.Offset;
            int got = 0, n;
            while (got < packed.Length && (n = fs.Read(packed, got, packed.Length - got)) > 0) got += n;
            if (fs.CanWrite) fs.Position = back;
            if (got != packed.Length) throw new InvalidDataException(L.T("Pacote truncado: ", "Truncated pack: ") + name);
            return packed;
        }

        private void CloseStreams()
        {
            foreach (var s in open.Values) s.Dispose();
            open.Clear();
        }

        // ---------------------------------------------------------------- cache local (destinos de rede)

        private string EnsureCached(string kind, string file, string source)
        {
            string local = Path.Combine(cacheDir, kind, file);
            if (File.Exists(FileSystem.Long(local))) return FileSystem.Long(local);
            try
            {
                Directory.CreateDirectory(FileSystem.Long(Path.GetDirectoryName(local)));
                string tmp = local + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.Copy(source, FileSystem.Long(tmp), true);
                FileSystem.MoveReplace(tmp, local);
                return FileSystem.Long(local);
            }
            catch (FileNotFoundException) { throw; }
            catch (DirectoryNotFoundException) { throw; }
            catch (IOException) { return null; } // sem espaço local, por exemplo: lê direto do destino
            catch (UnauthorizedAccessException) { return null; }
        }

        private byte[] ReadImmutable(string kind, string file, string source)
        {
            if (cacheDir == null) return File.ReadAllBytes(source);
            var data = File.ReadAllBytes(EnsureCached(kind, file, source) ?? source);
            if (kind == "index")
            {
                int body = data.Length - Hash256.Size;
                if (body < 0 || !Hash256.Compute(data, 0, body).Equals(Hash256.FromBytes(data, body)))
                {
                    FileSystem.TryDelete(Path.Combine(cacheDir, kind, file));
                    return File.ReadAllBytes(EnsureCached(kind, file, source) ?? source);
                }
            }
            return data;
        }

        private bool EvictFromCache(string pack)
        {
            if (cacheDir == null || pack[0] != 'm') return false;
            CloseStreams();
            return FileSystem.TryDelete(Path.Combine(cacheDir, "packs", pack + ".pack"));
        }

        private void TrimCache()
        {
            if (cacheDir == null || !Directory.Exists(cacheDir)) return;
            var valid = new HashSet<string>(packNames.Select(p => p + ".pack"), StringComparer.OrdinalIgnoreCase);
            valid.UnionWith(Files(IndexDir, "*.idx").Select(Path.GetFileName));
            foreach (var f in Files(cacheDir, "*").Where(f => !valid.Contains(Path.GetFileName(f)))) FileSystem.TryDelete(f);
        }

        // ---------------------------------------------------------------- snapshots e árvores

        public List<Snapshot> ListSnapshots()
        {
            var list = new List<Snapshot>();
            foreach (var f in Files(SnapshotDir, "*.snap"))
            {
                string id = Path.GetFileNameWithoutExtension(f);
                lock (snapshotCache) if (snapshotCache.TryGetValue(id, out var known)) { list.Add(known); continue; }
                try
                {
                    var s = Snapshot.Parse(id, File.ReadAllBytes(f));
                    lock (snapshotCache) snapshotCache[id] = s;
                    list.Add(s);
                }
                catch (FileNotFoundException) { } // removido pela retenção neste instante
            }
            return list.OrderByDescending(s => s.TimeUtc).ToList();
        }

        public void SaveSnapshot(Snapshot s)
        {
            Flush();
            s.Id = s.TimeUtc.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
            FileSystem.WriteAtomic(Path.Combine(SnapshotDir, s.Id + ".snap"), s.Serialize());
        }

        public void DeleteSnapshot(Snapshot s) => File.Delete(FileSystem.Long(Path.Combine(SnapshotDir, s.Id + ".snap")));

        public List<Entry> ReadRoot(Snapshot s)
        {
            var roots = Tree.Deserialize(Read(s.Root), true);
            foreach (var e in roots) e.Name = CurrentRoot(e.Name, s.TimeUtc);
            return roots;
        }
        private List<Entry> ReadDirectory(Entry dir) => dir.Blobs.Length == 0 ? new List<Entry>() : Tree.Deserialize(Read(dir.Blobs[0]), false);

        /// <summary>Conteúdo de uma pasta, já com as alterações registradas depois do snapshot.</summary>
        public List<Entry> Children(Entry dir) =>
            dir.Overlay == null ? ReadDirectory(dir) : dir.Overlay.Merge(dir.Overlay.Fresh ? new List<Entry>() : ReadDirectory(dir));

        // ---------------------------------------------------------------- diário

        private string JournalDir => Path.Combine(Root, "changes");

        private static string JournalName(string day, int number) => day + "-" + number.ToString("000", CultureInfo.InvariantCulture) + ".log";
        private static int JournalNumber(string name) =>
            name.Length > 13 && int.TryParse(name.Substring(9, name.Length - 13), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 1;

        public List<FileInfo> JournalFiles()
        {
            var dir = new DirectoryInfo(FileSystem.Long(JournalDir));
            return dir.Exists ? dir.GetFiles("*.log").OrderBy(f => f.Name, StringComparer.Ordinal).ToList() : new List<FileInfo>();
        }

        /// <summary>
        /// Lê os registros completos a partir de "offset" e o avança. Para no primeiro registro incompleto:
        /// é uma gravação em andamento ou interrompida.
        /// </summary>
        public List<Commit> ReadJournal(string name, ref long offset)
        {
            var list = new List<Commit>();
            byte[] data;
            try
            {
                using (var fs = new FileStream(FileSystem.Long(Path.Combine(JournalDir, name)), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Position = Math.Min(offset, fs.Length);
                    data = new byte[fs.Length - fs.Position];
                    int got = 0, n;
                    while (got < data.Length && (n = fs.Read(data, got, data.Length - got)) > 0) got += n;
                }
            }
            catch (FileNotFoundException) { return list; }
            int at = 0;
            while (data.Length - at >= 12 + Hash256.Size && BitConverter.ToUInt32(data, at) == CommitMagic)
            {
                int packed = BitConverter.ToInt32(data, at + 4), raw = BitConverter.ToInt32(data, at + 8);
                if (packed < 0 || raw < 0 || (long)at + 12 + packed + Hash256.Size > data.Length) break;
                if (!Hash256.Compute(data, at, 12 + packed).Equals(Hash256.FromBytes(data, at + 12 + packed))) break;
                var body = new byte[packed];
                Buffer.BlockCopy(data, at + 12, body, 0, packed);
                var commit = Commit.Deserialize(Compression.Unpack(body, raw));
                if (Adoptions.Count > 0) foreach (var c in commit.Changes) c.MoveRoot(CurrentRoot(c.Path[0], commit.TimeUtc));
                list.Add(commit);
                at += 12 + packed + Hash256.Size;
            }
            offset += at;
            return list;
        }

        /// <summary>Registra alterações cujo conteúdo já foi armazenado. O que existe no diário nunca é regravado.</summary>
        public void AppendCommits(IList<Commit> commits)
        {
            Flush();
            if (lockFile == null) throw new InvalidOperationException(L.T("Gravação sem trava.", "Write without a lock."));
            if (format == 1)
            {
                // Uma versão antiga do programa não conhece o diário e apagaria os blocos dele na limpeza: passa a recusar o backup.
                Directory.CreateDirectory(FileSystem.Long(JournalDir));
                FileSystem.WriteAtomic(Path.Combine(Root, MarkerFile), Marker(Id));
                format = 2;
            }
            foreach (var day in commits.GroupBy(c => c.TimeUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)))
            {
                using (var ms = new MemoryStream())
                {
                    foreach (var c in day)
                    {
                        var raw = c.Serialize();
                        var packed = Compression.Pack(raw, 0, raw.Length);
                        long start = ms.Length;
                        ms.Write(BitConverter.GetBytes(CommitMagic), 0, 4);
                        ms.Write(BitConverter.GetBytes(packed.Length), 0, 4);
                        ms.Write(BitConverter.GetBytes(raw.Length), 0, 4);
                        ms.Write(packed, 0, packed.Length);
                        var w = new BinaryWriter(ms);
                        Hash256.Compute(ms.GetBuffer(), (int)start, 12 + packed.Length).Write(w);
                        w.Flush();
                    }
                    for (int i = JournalFiles().Where(f => f.Name.StartsWith(day.Key, StringComparison.Ordinal)).Select(f => JournalNumber(f.Name)).DefaultIfEmpty(1).Max(); ; i++)
                    {
                        string name = JournalName(day.Key, i);
                        // Se a última gravação foi interrompida no meio, deixa aquele arquivo como está e começa outro.
                        var info = new FileInfo(FileSystem.Long(Path.Combine(JournalDir, name)));
                        if (info.Exists && !(checkedJournals.TryGetValue(name, out long good) && good == info.Length))
                        {
                            good = 0;
                            ReadJournal(name, ref good);
                            if (good != info.Length) continue;
                        }
                        using (var fs = new FileStream(info.FullName, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete))
                        {
                            fs.Write(ms.GetBuffer(), 0, (int)ms.Length);
                            fs.Flush(true);
                            checkedJournals[name] = fs.Position;
                        }
                        BytesWritten += ms.Length;
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Apaga os registros anteriores a "floor". O dia em que ele cai é copiado para outro arquivo sem o começo; se isto
        /// for interrompido, sobram registros repetidos, que a leitura ignora. Devolve se algo saiu.
        /// </summary>
        public bool TrimJournal(DateTime floor)
        {
            string day = floor.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var old = JournalFiles().Where(f => string.CompareOrdinal(f.Name, day) < 0).ToList();
            var same = JournalFiles().Where(f => f.Name.StartsWith(day, StringComparison.Ordinal)).ToList();
            var records = same.SelectMany(f => { long offset = 0; return ReadJournal(f.Name, ref offset); }).ToList();
            if (records.Any(c => c.TimeUtc < floor))
            {
                var keep = records.Where(c => c.TimeUtc >= floor).ToList();
                // Sempre um número novo, mesmo vazio: quem está com o histórico aberto percebe a troca pelos nomes.
                int next = JournalNumber(same.Last().Name) + 1;
                using (File.Create(FileSystem.Long(Path.Combine(JournalDir, JournalName(day, next))))) { }
                if (keep.Count > 0) AppendCommits(keep);
                old.AddRange(same);
            }
            foreach (var f in old) File.Delete(f.FullName);
            return old.Count > 0;
        }

        /// <summary>Blocos de conteúdo de um arquivo, na ordem.</summary>
        public IEnumerable<Hash256> ContentBlobs(Entry file)
        {
            if (!file.Indirect) return file.Blobs;
            return file.Blobs.SelectMany(list =>
            {
                var raw = Read(list);
                return Enumerable.Range(0, raw.Length / Hash256.Size).Select(i => Hash256.FromBytes(raw, i * Hash256.Size));
            });
        }

        /// <summary>Encontra um item pelo caminho (o primeiro elemento é a pasta monitorada). Null se não existir.</summary>
        public Entry Find(Snapshot s, IEnumerable<string> path)
        {
            Entry current = null;
            foreach (var name in path)
            {
                if (current != null && !current.IsDirectory) return null;
                var items = current == null ? ReadRoot(s) : ReadDirectory(current);
                current = items.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
                if (current == null) return null;
            }
            return current;
        }

        // ---------------------------------------------------------------- sincronização

        /// <summary>
        /// Copia para cá um snapshot de outro backup, só com os blocos que faltam. O snapshot aparece por último,
        /// quando tudo o que ele usa já está gravado. "seen" evita percorrer de novo pastas já tratadas nesta sincronização.
        /// </summary>
        public void Import(Repository from, Snapshot s, HashSet<Hash256> seen, Action<long, long> report, CancellationToken cancel)
        {
            try
            {
                ImportTree(from, s.Root, true, seen, report, cancel);
                SaveSnapshot(s);
            }
            catch (OperationCanceledException)
            {
                Flush(); // o que já foi enviado será aproveitado na próxima vez
                throw;
            }
        }

        private void ImportTree(Repository from, Hash256 tree, bool isRoot, HashSet<Hash256> seen, Action<long, long> report, CancellationToken cancel)
        {
            var raw = from.Read(tree, out var packed);
            foreach (var e in Tree.Deserialize(raw, isRoot))
            {
                cancel.ThrowIfCancellationRequested();
                if (!e.IsDirectory)
                {
                    ImportFile(from, e, report, cancel);
                }
                else if (!seen.Contains(e.Blobs[0]))
                {
                    ImportTree(from, e.Blobs[0], false, seen, report, cancel);
                    continue;
                }
                report(e.FileCount, 0);
            }
            lock (gate) if (!index.ContainsKey(tree)) Append(tree, packed, raw.Length, true);
            seen.Add(tree);
        }

        /// <summary>Copia para cá registros do diário de outro backup, com o conteúdo que faltar.</summary>
        public void Import(Repository from, IList<Commit> commits, Action<long, long> report, CancellationToken cancel)
        {
            foreach (var c in commits)
                foreach (var x in c.Changes)
                {
                    if (x.Kind != ChangeKind.Delete && !x.Entry.IsDirectory) ImportFile(from, x.Entry, report, cancel);
                    report(1, 0);
                }
            AppendCommits(commits);
        }

        private void ImportFile(Repository from, Entry file, Action<long, long> report, CancellationToken cancel)
        {
            foreach (var h in from.ContentBlobs(file))
            {
                cancel.ThrowIfCancellationRequested();
                long bytes = ImportBlob(from, h, false);
                if (bytes > 0) report(0, bytes);
            }
            if (file.Indirect) foreach (var list in file.Blobs) ImportBlob(from, list, true);
        }

        private long ImportBlob(Repository from, Hash256 hash, bool meta)
        {
            if (Contains(hash)) return 0;
            var raw = from.Read(hash, out var packed);
            lock (gate) Append(hash, packed, raw.Length, meta);
            return packed.Length;
        }

        // ---------------------------------------------------------------- limpeza e verificação

        /// <summary>Blocos em uso, somados aos poucos. Lança exceção se qualquer pasta estiver ilegível.</summary>
        private sealed class LiveSet
        {
            private readonly Repository repo;
            private readonly CancellationToken cancel;
            public readonly HashSet<Hash256> Blobs = new HashSet<Hash256>();
            public long Bytes;

            public LiveSet(Repository repo, CancellationToken cancel) { this.repo = repo; this.cancel = cancel; }

            private bool Add(Hash256 h)
            {
                if (!Blobs.Add(h)) return false;
                if (repo.index.TryGetValue(h, out var l)) Bytes += l.Length + 88; // com a parte dele no pacote e no índice
                return true;
            }

            private void Add(Entry e, Stack<Entry> todo)
            {
                if (e.IsDirectory)
                {
                    if (e.Blobs.Length > 0 && Add(e.Blobs[0])) todo.Push(e);
                    return;
                }
                if (e.Indirect)
                {
                    bool fresh = false;
                    foreach (var l in e.Blobs) fresh |= Add(l);
                    if (!fresh) return;
                }
                foreach (var h in repo.ContentBlobs(e)) Add(h);
            }

            public void Add(Snapshot s)
            {
                var todo = new Stack<Entry>();
                if (Add(s.Root)) foreach (var e in repo.ReadRoot(s)) Add(e, todo);
                while (todo.Count > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    foreach (var e in repo.ReadDirectory(todo.Pop())) Add(e, todo);
                }
            }

            public void Add(Commit c)
            {
                cancel.ThrowIfCancellationRequested();
                foreach (var x in c.Changes)
                    if (x.Kind != ChangeKind.Delete && !x.Entry.IsDirectory) Add(x.Entry, null);
            }
        }

        private HashSet<Hash256> CollectLive(CancellationToken cancel)
        {
            var live = new LiveSet(this, cancel);
            var history = new History(this);
            foreach (var s in history.Snapshots) live.Add(s);
            foreach (var c in history.Commits) live.Add(c);
            return live.Blobs;
        }

        /// <summary>
        /// Até onde o histórico cabe em "target" bytes, contando do presente para trás. O estado atual e as cópias
        /// manuais entram sempre; "fits" diz se ao menos eles cabem.
        /// </summary>
        public DateTime SpaceFloor(long target, out bool fits, CancellationToken cancel)
        {
            var history = new History(this);
            var live = new LiveSet(this, cancel);
            var snapshots = history.Snapshots;
            fits = true;
            if (snapshots.Count == 0) return DateTime.MinValue;
            foreach (var s in snapshots.Where(s => s.Manual)) live.Add(s);
            int commit = history.Commits.Count;
            for (int i = snapshots.Count - 1; i >= 0; i--)
            {
                live.Add(snapshots[i]);
                if (i == snapshots.Count - 1) fits = live.Bytes <= target;
                for (; commit > 0 && history.Commits[commit - 1].TimeUtc >= snapshots[i].TimeUtc; commit--) live.Add(history.Commits[commit - 1]);
                if (live.Bytes <= target) continue;
                return snapshots[Math.Min(i + 1, snapshots.Count - 1)].TimeUtc;
            }
            return DateTime.MinValue;
        }

        public long PackBytes(out int small)
        {
            var sizes = Files(Path.Combine(Root, "packs"), "*.pack").Select(f => new FileInfo(f).Length).ToList();
            small = sizes.Count(n => n < SmallPack);
            return sizes.Sum();
        }

        /// <summary>Libera o espaço dos blocos que nenhum snapshot usa mais. Devolve os bytes liberados.</summary>
        /// <remarks>density: pacotes com uma fração útil menor que esta são regravados.</remarks>
        public long CollectGarbage(CancellationToken cancel, double density = 0.7)
        {
            if (lockFile == null) throw new InvalidOperationException(L.T("Limpeza sem trava.", "Cleanup without a lock."));
            lock (gate)
            {
                Flush();
                var live = CollectLive(cancel);
                foreach (var h in live)
                    if (!index.ContainsKey(h)) throw new InvalidDataException(L.T("O backup tem blocos ausentes; a limpeza foi cancelada por segurança.", "The backup has missing blocks; cleanup was canceled for safety."));

                var files = Files(Path.Combine(Root, "packs"), "*.pack")
                    .ToDictionary(Path.GetFileNameWithoutExtension, f => new FileInfo(f).Length);
                long before = files.Values.Sum();

                var content = GroupByPack(index.Where(kv => live.Contains(kv.Key)));

                // Reescreve pacotes com muito espaço morto e junta pacotes pequenos quando há muitos.
                var small = content.Keys.Where(p => files.TryGetValue(p, out long n) && n < SmallPack).ToList();
                var rewrite = new HashSet<string>(small.Count > SmallPackLimit ? small : new List<string>());
                foreach (var p in content)
                    if (files.TryGetValue(p.Key, out long size) && p.Value.Sum(b => (long)b.Length + 44) < size * density) rewrite.Add(p.Key);

                collecting = true; // os pacotes novos precisam continuar em "pending" até o índice completo
                foreach (var name in rewrite)
                {
                    foreach (var b in content[name].OrderBy(b => b.Offset))
                    {
                        cancel.ThrowIfCancellationRequested();
                        var loc = index[b.Hash];
                        var packed = ReadPacked(loc);
                        if (!Hash256.Compute(Compression.Unpack(packed, b.RawLength), 0, b.RawLength).Equals(b.Hash))
                            throw new InvalidDataException(L.T("Bloco corrompido; a limpeza foi cancelada por segurança.", "Corrupted block; cleanup was canceled for safety."));
                        Append(b.Hash, packed, b.RawLength, name[0] == 'm');
                    }
                    content.Remove(name);
                }
                var w = dataWriter; FinishPack(ref w, false);
                w = metaWriter; FinishPack(ref w, true);
                foreach (var p in pending) content[p.Key] = p.Value;
                collecting = false;

                var kept = new HashSet<Hash256>(content.Values.SelectMany(l => l).Select(b => b.Hash));
                if (!live.IsSubsetOf(kept)) throw new InvalidOperationException(L.T("Limpeza inconsistente; nada foi apagado.", "Inconsistent cleanup; nothing was deleted."));

                var oldIndexes = Files(IndexDir, "*.idx");
                bool drop = files.Keys.Any(f => !content.ContainsKey(f));
                if (!drop && oldIndexes.Length <= 8) return 0;

                // Só apaga o antigo depois que o índice novo, completo, está gravado.
                WriteIndex(content);
                pending.Clear();
                pendingBytes = 0;
                CloseStreams();
                foreach (var f in oldIndexes) File.Delete(f);
                foreach (var name in files.Keys.Where(f => !content.ContainsKey(f))) FileSystem.TryDelete(PackPath(name));
                LoadIndex();
                TrimCache();
                return before - Files(Path.Combine(Root, "packs"), "*.pack").Sum(f => new FileInfo(f).Length);
            }
        }

        /// <summary>Relê e confere todos os blocos usados. Devolve a lista de problemas.</summary>
        public List<string> Verify(Action<long, long> progress, CancellationToken cancel)
        {
            var problems = new List<string>();
            HashSet<Hash256> live;
            try { live = CollectLive(cancel); }
            catch (Exception e) when (e is IOException || e is InvalidDataException) { problems.Add(e.Message); return problems; }
            var ordered = live.OrderBy(h => index.TryGetValue(h, out var l) ? ((long)l.Pack << 32) + l.Offset : -1).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                try { Read(ordered[i]); }
                catch (Exception e) when (e is IOException || e is InvalidDataException) { problems.Add(e.Message); }
                progress?.Invoke(i + 1, ordered.Count);
            }
            return problems;
        }

        public long SizeOnDisk() => Files(Root, "*").Sum(f => { try { return new FileInfo(f).Length; } catch (IOException) { return 0; } });

        public void Dispose()
        {
            lock (gate)
            {
                CloseStreams();
                foreach (var w in new[] { dataWriter, metaWriter })
                {
                    if (w == null) continue;
                    try { w.Stream.Dispose(); } catch (IOException) { }
                    FileSystem.TryDelete(w.TempPath);
                }
                dataWriter = metaWriter = null;
                lockFile?.Dispose();
                lockFile = null;
            }
        }
    }
}
