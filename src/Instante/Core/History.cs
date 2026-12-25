using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Instante.Core
{
    internal enum ChangeKind : byte
    {
        Put,    // arquivo novo ou com conteúdo novo; ou pasta nova
        Touch,  // só a data mudou: não é uma versão, mas evita reler o arquivo a cada varredura
        Delete
    }

    /// <summary>O que aconteceu com um arquivo ou pasta.</summary>
    internal sealed class Change
    {
        public ChangeKind Kind;
        public bool IsNew;
        public string[] Path;          // o primeiro elemento é a pasta monitorada
        public Entry Entry;            // em exclusões, o item como era antes
        public long DeltaSize, DeltaCount;
        private string storedRoot;     // como está no diário, se o backup mudou de computador depois

        public string StoredRoot => storedRoot ?? Path[0];

        public void MoveRoot(string name)
        {
            if (name == Path[0]) return;
            storedRoot = StoredRoot;
            Path[0] = name;
            if (Path.Length == 1) Entry.Name = name;
        }
    }

    /// <summary>Alterações gravadas juntas, no mesmo instante. É a unidade do diário: ou entra inteira, ou não entra.</summary>
    internal sealed class Commit
    {
        public DateTime TimeUtc;
        public List<Change> Changes = new List<Change>();

        public DateTime Time => TimeUtc.ToLocalTime();
        public IEnumerable<Change> Visible => Changes.Where(c => c.Kind != ChangeKind.Touch);

        public byte[] Serialize()
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(TimeUtc.Ticks);
                w.Write(Changes.Count);
                foreach (var c in Changes)
                {
                    w.Write((byte)c.Kind);
                    w.Write(c.IsNew);
                    w.Write(c.Path.Length);
                    w.Write(c.StoredRoot);
                    foreach (var p in c.Path.Skip(1)) w.Write(p);
                    w.Write(c.DeltaSize);
                    w.Write(c.DeltaCount);
                    var entry = Tree.Serialize(new List<Entry> { c.Entry });
                    w.Write(entry.Length);
                    w.Write(entry);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        public static Commit Deserialize(byte[] data)
        {
            using (var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
            {
                var commit = new Commit { TimeUtc = new DateTime(r.ReadInt64(), DateTimeKind.Utc) };
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                {
                    var c = new Change { Kind = (ChangeKind)r.ReadByte(), IsNew = r.ReadBoolean() };
                    int depth = r.ReadInt32();
                    if (depth < 1 || depth > data.Length) throw new InvalidDataException(L.T("Registro de alterações corrompido.", "Corrupted change record."));
                    c.Path = new string[depth];
                    for (int p = 0; p < depth; p++)
                    {
                        c.Path[p] = r.ReadString();
                        if (p > 0) Tree.CheckName(c.Path[p]);
                    }
                    c.DeltaSize = r.ReadInt64();
                    c.DeltaCount = r.ReadInt64();
                    c.Entry = Tree.Deserialize(r.ReadBytes(r.ReadInt32()), true).Single();
                    c.Entry.Name = c.Path[depth - 1];
                    commit.Changes.Add(c);
                }
                return commit;
            }
        }
    }

    /// <summary>Diferenças acumuladas sobre a árvore gravada em um snapshot. Só existem nós para o que mudou.</summary>
    internal sealed class OverlayNode
    {
        public Entry Put;
        public bool Deleted;
        public bool Fresh;             // o que havia nesta pasta antes não vale mais
        public long Size, Count;       // diferença em relação à árvore gravada
        public Dictionary<string, OverlayNode> Children;

        public OverlayNode Child(string name)
        {
            if (Children == null) Children = new Dictionary<string, OverlayNode>(StringComparer.OrdinalIgnoreCase);
            if (!Children.TryGetValue(name, out var c)) Children[name] = c = new OverlayNode();
            return c;
        }

        public List<Entry> Merge(List<Entry> items)
        {
            if (Children == null) return items;
            var result = new List<Entry>();
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in items)
            {
                known.Add(e.Name);
                if (!Children.TryGetValue(e.Name, out var n)) result.Add(e);
                else if (!n.Deleted) result.Add(n.Build(e.Name, e));
            }
            foreach (var c in Children)
                if (!c.Value.Deleted && !known.Contains(c.Key)) result.Add(c.Value.Build(c.Key, null));
            return result;
        }

        private Entry Build(string name, Entry stored)
        {
            var e = (Put ?? stored)?.Clone() ?? new Entry { Name = name, IsDirectory = true, Attributes = FileAttributes.Directory };
            if (Put != null && !Put.IsDirectory) return e;
            if (Put == null && Fresh) { e.Blobs = new Hash256[0]; e.Size = e.FileCount = 0; }
            e.IsDirectory = true;
            e.Size += Size;
            e.FileCount += Count;
            e.Overlay = this;
            return e;
        }
    }

    /// <summary>As pastas como estavam em um momento: o snapshot anterior mais as alterações registradas depois dele.</summary>
    internal sealed class View
    {
        private readonly Repository repo;
        private readonly Snapshot start;
        private readonly OverlayNode top = new OverlayNode();

        public View(Repository repo, Snapshot start) { this.repo = repo; this.start = start; }

        public void Apply(Commit commit)
        {
            foreach (var c in commit.Changes)
            {
                var node = top;
                for (int i = 0; ; i++)
                {
                    node.Size += c.DeltaSize;
                    node.Count += c.DeltaCount;
                    node = node.Child(c.Path[i]);
                    if (i == c.Path.Length - 1) break;
                    if (node.Deleted) { node.Deleted = false; node.Fresh = true; }
                }
                node.Deleted = c.Kind == ChangeKind.Delete;
                node.Put = node.Deleted ? null : c.Entry;
                node.Fresh = true;
                node.Size = node.Count = 0;
                node.Children = null;
            }
        }

        public List<Entry> Roots() => top.Merge(start == null ? new List<Entry>() : repo.ReadRoot(start));

        public Entry Find(IEnumerable<string> path)
        {
            Entry current = null;
            foreach (var name in path)
            {
                if (current != null && !current.IsDirectory) return null;
                current = (current == null ? Roots() : repo.Children(current)).FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
                if (current == null) return null;
            }
            return current;
        }
    }

    internal struct FileVersion
    {
        public DateTime TimeUtc;
        public Entry Entry;
    }

    /// <summary>Snapshots e diário de um backup, na ordem do tempo. As listas publicadas nunca são alteradas, só trocadas.</summary>
    internal sealed class History
    {
        private readonly bool recentOnly;
        private readonly Dictionary<string, long> offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, List<KeyValuePair<Commit, Change>>> byFolder;
        private View now;
        private Snapshot nowStart;
        private int nowCount;

        public Repository Repo { get; }
        public List<Snapshot> Snapshots { get; private set; } = new List<Snapshot>();
        public List<Commit> Commits { get; private set; } = new List<Commit>();

        /// <summary>Com recentOnly, carrega só o necessário para conhecer o estado atual.</summary>
        public History(Repository repo, bool recentOnly = false)
        {
            Repo = repo;
            this.recentOnly = recentOnly;
            Refresh();
        }

        public DateTime LastTime
        {
            get
            {
                var a = Snapshots.Count > 0 ? Snapshots[Snapshots.Count - 1].TimeUtc : DateTime.MinValue;
                var b = Commits.Count > 0 ? Commits[Commits.Count - 1].TimeUtc : DateTime.MinValue;
                return a > b ? a : b;
            }
        }

        /// <summary>O relógio pode ter sido atrasado; a linha do tempo precisa continuar em ordem.</summary>
        public DateTime NextTime()
        {
            var t = DateTime.UtcNow;
            if (t <= LastTime) t = LastTime.AddTicks(1);
            // Um registro novo nunca pode parecer anterior à mudança de computador.
            var adopted = Repo.Adoptions.Select(a => a.TimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
            return t > adopted ? t : adopted.AddTicks(1);
        }

        /// <summary>Lê o que foi acrescentado desde a última vez. Devolve se algo mudou.</summary>
        public bool Refresh()
        {
            lock (this)
            {
                var snapshots = Repo.ListSnapshots();
                snapshots.Reverse();
                bool changed = !snapshots.Select(s => s.Id).SequenceEqual(Snapshots.Select(s => s.Id));
                if (changed) Snapshots = snapshots;

                string from = recentOnly && snapshots.Count > 0 ? snapshots[snapshots.Count - 1].TimeUtc.ToString("yyyyMMdd") : "";
                var files = Repo.JournalFiles().Where(f => string.CompareOrdinal(f.Name, from) >= 0).ToList();
                var commits = Commits;
                if (offsets.Keys.Except(files.Select(f => f.Name)).Any())
                {
                    offsets.Clear(); // a retenção apagou dias antigos
                    commits = new List<Commit>();
                    changed = true;
                }
                var added = new List<Commit>();
                foreach (var f in files)
                {
                    offsets.TryGetValue(f.Name, out long offset);
                    if (f.Length <= offset) continue;
                    added.AddRange(Repo.ReadJournal(f.Name, ref offset));
                    offsets[f.Name] = offset;
                }
                if (added.Count == 0 && commits == Commits && !changed) return false;

                bool inOrder = commits == Commits && (added.Count == 0 || added.Min(c => c.TimeUtc) > (commits.Count > 0 ? commits[commits.Count - 1].TimeUtc : DateTime.MinValue));
                // Os dois lados de uma sincronização interrompida podem repetir um registro.
                Commits = commits.Concat(added).GroupBy(c => c.TimeUtc).Select(g => g.First()).OrderBy(c => c.TimeUtc).ToList();
                byFolder = null;
                if (!inOrder) now = null;
                return true;
            }
        }

        /// <summary>Acrescenta ao diário e à memória.</summary>
        public void Append(Commit commit)
        {
            lock (this)
            {
                Repo.AppendCommits(new[] { commit });
                Refresh();
            }
        }

        public View At(DateTime utc)
        {
            lock (this)
            {
                var start = Snapshots.LastOrDefault(s => s.TimeUtc <= utc);
                var view = new View(Repo, start);
                foreach (var c in Commits)
                    if (c.TimeUtc <= utc && (start == null || c.TimeUtc > start.TimeUtc)) view.Apply(c);
                return view;
            }
        }

        /// <summary>Estado atual, atualizado aos poucos conforme chegam novos registros.</summary>
        public View Now()
        {
            lock (this)
            {
                var start = Snapshots.LastOrDefault();
                if (now == null || start != nowStart)
                {
                    now = new View(Repo, start);
                    nowStart = start;
                    nowCount = start == null ? 0 : Commits.TakeWhile(c => c.TimeUtc <= start.TimeUtc).Count();
                }
                for (; nowCount < Commits.Count; nowCount++) now.Apply(Commits[nowCount]);
                return now;
            }
        }

        private static string Key(IEnumerable<string> path) => string.Join("|", path);

        private List<KeyValuePair<Commit, Change>> ChangesIn(IEnumerable<string> folder)
        {
            lock (this)
            {
                if (byFolder == null)
                {
                    byFolder = new Dictionary<string, List<KeyValuePair<Commit, Change>>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var commit in Commits)
                        foreach (var c in commit.Changes)
                        {
                            string key = Key(c.Path.Take(c.Path.Length - 1));
                            if (!byFolder.TryGetValue(key, out var list)) byFolder[key] = list = new List<KeyValuePair<Commit, Change>>();
                            list.Add(new KeyValuePair<Commit, Change>(commit, c));
                        }
                }
                return byFolder.TryGetValue(Key(folder), out var found) ? found : new List<KeyValuePair<Commit, Change>>();
            }
        }

        /// <summary>O que já existiu em uma pasta e tinha sido excluído até o momento indicado, com a data da exclusão.</summary>
        public List<Entry> DeletedIn(IEnumerable<string> folder, DateTime utc, IEnumerable<Entry> present)
        {
            var gone = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in ChangesIn(folder))
            {
                if (x.Key.TimeUtc > utc) break;
                gone.Remove(x.Value.Entry.Name);
                if (x.Value.Kind != ChangeKind.Delete) continue;
                var e = x.Value.Entry.Clone();
                e.DeletedUtc = x.Key.TimeUtc;
                gone[e.Name] = e;
            }
            foreach (var e in present) gone.Remove(e.Name);
            return gone.Values.ToList();
        }

        /// <summary>
        /// Uma pasta excluída como era antes de começar a ser apagada: uma pasta grande demora, e o conteúdo dela pode ter
        /// saído em vários registros antes da própria pasta.
        /// </summary>
        public View BeforeDeletion(IList<string> folder, DateTime deletedUtc)
        {
            List<Commit> commits;
            lock (this) commits = Commits;
            var start = deletedUtc;
            for (int i = commits.Count - 1; i >= 0 && commits[i].TimeUtc >= start.AddMinutes(-1); i--)
                if (commits[i].TimeUtc < start && commits[i].Changes.Any(c => c.Kind == ChangeKind.Delete && c.Path.Length > folder.Count &&
                        c.Path.Take(folder.Count).SequenceEqual(folder, StringComparer.OrdinalIgnoreCase))) start = commits[i].TimeUtc;
            return At(start.AddTicks(-1));
        }

        /// <summary>Versões distintas de um arquivo, da mais nova para a mais antiga.</summary>
        public List<FileVersion> Versions(string[] path)
        {
            List<Snapshot> snapshots;
            lock (this) snapshots = Snapshots;
            var all = ChangesIn(path.Take(path.Length - 1))
                .Where(x => x.Value.Kind == ChangeKind.Put && !x.Value.Entry.IsDirectory && string.Equals(x.Value.Entry.Name, path.Last(), StringComparison.OrdinalIgnoreCase))
                .Select(x => new FileVersion { TimeUtc = x.Key.TimeUtc, Entry = x.Value.Entry }).ToList();
            foreach (var s in snapshots)
            {
                var e = Repo.Find(s, path);
                if (e != null && !e.IsDirectory) all.Add(new FileVersion { TimeUtc = s.TimeUtc, Entry = e });
            }
            var result = new List<FileVersion>();
            foreach (var v in all.OrderBy(v => v.TimeUtc))
                if (result.Count == 0 || !result[result.Count - 1].Entry.SameContent(v.Entry)) result.Add(v);
            result.Reverse();
            return result;
        }
    }
}
