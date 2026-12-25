using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Instante.Core
{
    /// <summary>Falha no destino: interrompe o backup, ao contrário de um arquivo de origem ilegível.</summary>
    internal sealed class DestinationException : Exception
    {
        public DestinationException(Exception inner) : base(L.T("Falha ao acessar o destino: ", "Could not access the destination: ") + inner.Message, inner) { }
    }

    internal sealed class DamagedHistoryException : Exception
    {
        public DamagedHistoryException(Exception inner) : base(L.T("O último estado gravado está danificado: ", "The last saved state is damaged: ") + inner.Message, inner) { }
    }

    internal sealed class BackupProgress
    {
        public long Files, Bytes, ExpectedFiles;
        public string Current;
    }

    internal struct ScanResult
    {
        public int Changes;
        public long StoredBytes;
    }

    /// <summary>Compara as pastas com o último estado conhecido e registra só o que mudou. Serve para uma única operação.</summary>
    internal sealed class BackupEngine
    {
        private const int InlineBlobs = 64; // acima disso, a lista de blocos do arquivo vira blocos próprios

        private readonly Repository repo;
        private readonly Config config;
        private readonly CancellationToken cancel;
        private readonly Action<BackupProgress> report;
        private readonly BackupProgress progress = new BackupProgress();
        private readonly byte[] buffer = new byte[4 * Chunker.Max];
        private readonly List<Regex> nameRules = new List<Regex>(), pathRules = new List<Regex>();
        private readonly string[] ownFolders;
        private readonly History history;
        private readonly long writtenBefore;
        private readonly List<Change> changes = new List<Change>();
        private readonly Dictionary<string, Dictionary<string, Entry>> oldFolders = new Dictionary<string, Dictionary<string, Entry>>(StringComparer.OrdinalIgnoreCase);
        private View before;
        private bool storeTrees;

        public List<string> Warnings { get; } = new List<string>();
        /// <summary>Gravar um ponto de referência mesmo sem ter chegado a hora.</summary>
        public bool Renew;
        public IReadOnlyList<Change> Changes => changes;
        public List<string> Unreadable { get; } = new List<string>();
        /// <summary>O último registro com alterações visíveis, se houve algum.</summary>
        public Commit Saved { get; private set; }

        public BackupEngine(History history, Config config, Action<BackupProgress> report, CancellationToken cancel)
        {
            this.history = history;
            repo = history.Repo;
            writtenBefore = repo.BytesWritten;
            this.config = config;
            this.report = report;
            this.cancel = cancel;
            ownFolders = config.OwnFolders().Concat(new[] { repo.Root }).ToArray();
            foreach (var rule in config.Exclusions.Select(r => r.Trim().TrimEnd('\\')).Where(r => r.Length > 0))
            {
                var regex = new Regex("^" + Regex.Escape(rule).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                (rule.Contains("\\") ? pathRules : nameRules).Add(regex);
            }
        }

        /// <summary>
        /// Varre todas as pastas e registra o que mudou desde o último estado conhecido. Na primeira vez, e depois
        /// cerca de uma vez por dia, grava também um ponto de referência com a árvore completa.
        /// </summary>
        public ScanResult Scan()
        {
            try { return Scan(false); }
            catch (DamagedHistoryException e)
            {
                // O estado anterior está ilegível: relê tudo da origem e cria um ponto de referência novo.
                Warnings.Add(e.Message);
                changes.Clear();
                return Scan(true);
            }
        }

        private ScanResult Scan(bool restart)
        {
            var last = history.Snapshots.LastOrDefault();
            before = last == null || restart ? null : history.Now();
            int since = last == null ? 0 : history.Commits.Count(c => c.TimeUtc > last.TimeUtc);
            storeTrees = before == null || Renew || since > 5000 || (since > 0 && (DateTime.UtcNow - last.TimeUtc).TotalHours >= 24);
            progress.Files = progress.Bytes = 0;
            progress.ExpectedFiles = last?.Files ?? 0;

            var known = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            if (before != null) foreach (var e in Previous(before.Roots)) known[e.Name] = e;
            var roots = new List<Entry>();
            try
            {
                foreach (var source in config.Sources)
                {
                    known.TryGetValue(source, out var old);
                    known.Remove(source);
                    var e = BackupDirectory(source, new[] { source }, FileAttributes.Directory, 0, old);
                    if (e != null) roots.Add(e);
                }
                if (roots.Count == 0) throw new IOException(L.T("Nenhuma das pastas monitoradas pôde ser lida.", "None of the monitored folders could be read."));
                foreach (var gone in known.Values) Record(ChangeKind.Delete, new[] { gone.Name }, gone, gone);

                var result = new ScanResult { Changes = before == null ? (int)roots.Sum(r => r.FileCount) : changes.Count(c => c.Kind != ChangeKind.Touch) };
                if (before != null) Commit();
                if (storeTrees)
                {
                    var s = new Snapshot
                    {
                        TimeUtc = history.NextTime(),
                        Root = Store(Tree.Serialize(roots)),
                        Files = roots.Sum(r => r.FileCount),
                        Bytes = roots.Sum(r => r.Size),
                        NewFiles = last == null ? roots.Sum(r => r.FileCount) : 0,
                        Warnings = Warnings.Count
                    };
                    Destination(repo.Flush);
                    s.StoredBytes = repo.BytesWritten;
                    Destination(() => repo.SaveSnapshot(s));
                    history.Refresh();
                }
                result.StoredBytes = repo.BytesWritten - writtenBefore;
                return result;
            }
            catch (OperationCanceledException)
            {
                repo.Flush(); // o que já foi copiado será aproveitado na próxima vez
                throw;
            }
        }

        /// <summary>
        /// Registra o estado atual só dos caminhos indicados. O valor diz se a própria pasta foi criada, movida ou
        /// renomeada (e não apenas algo dentro dela). Devolve os que não puderam ser lidos agora.
        /// </summary>
        public List<string> Update(IDictionary<string, bool> paths)
        {
            before = history.Now();
            var covered = new List<string>();
            foreach (var item in paths.OrderBy(p => p.Key.Length).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (covered.Any(c => Config.IsInside(item.Key, c))) continue;
                string source = config.Sources.FirstOrDefault(s => Config.IsInside(item.Key, s));
                if (source == null || IsExcluded(item.Key)) continue;
                if (!Directory.Exists(FileSystem.Long(source))) continue; // unidade desconectada não é exclusão
                var names = item.Key.Substring(source.TrimEnd('\\').Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                if (names.Length == 0) continue;

                // Se uma pasta acima ainda não é conhecida, o que falta registrar é ela inteira.
                var path = new List<string> { source };
                string full = source;
                bool structural = item.Value;
                Entry old = null;
                for (int i = 0; i < names.Length; i++)
                {
                    old = OldChild(path, names[i]);
                    path.Add(names[i]);
                    full = Path.Combine(full, names[i]);
                    if (i < names.Length - 1 && (old == null || !old.IsDirectory)) { structural = true; break; }
                }
                if (covered.Any(c => Config.IsInside(full, c))) continue;

                FoundItem? found;
                try { found = FileSystem.Stat(full); }
                catch (IOException) { Unreadable.Add(full); continue; }
                if (found == null)
                {
                    if (old == null) continue;
                    // Se a pasta também se foi, é uma exclusão só: a da pasta inteira.
                    while (path.Count > 2 && !Directory.Exists(FileSystem.Long(Path.GetDirectoryName(full))))
                    {
                        full = Path.GetDirectoryName(full);
                        path.RemoveAt(path.Count - 1);
                        old = OldChild(path.GetRange(0, path.Count - 1), path[path.Count - 1]);
                    }
                    Record(ChangeKind.Delete, path.ToArray(), old, old);
                    if (old.IsDirectory) covered.Add(full);
                }
                else if (found.Value.IsDirectory)
                {
                    if (old != null && old.IsDirectory && !structural) continue;
                    BackupItem(full, path.ToArray(), found.Value, old);
                    covered.Add(full);
                }
                else BackupItem(full, path.ToArray(), found.Value, old);
            }
            Commit();
            return Unreadable;
        }

        /// <summary>Consulta uma pasta do estado anterior, lendo cada uma só uma vez por lote.</summary>
        private Entry OldChild(List<string> folder, string name)
        {
            string key = string.Join("|", folder);
            if (!oldFolders.TryGetValue(key, out var items))
            {
                items = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                var dir = Previous(() => before.Find(folder));
                if (dir != null && dir.IsDirectory) foreach (var e in Previous(() => repo.Children(dir))) items[e.Name] = e;
                oldFolders[key] = items;
            }
            return items.TryGetValue(name, out var found) ? found : null;
        }

        private void Commit()
        {
            // Em partes, para um lote enorme não virar um registro só.
            for (int i = 0; i < changes.Count; i += 5000)
            {
                var part = new Commit { TimeUtc = history.NextTime(), Changes = changes.GetRange(i, Math.Min(5000, changes.Count - i)) };
                Destination(() => history.Append(part));
                if (part.Visible.Any()) Saved = part;
            }
        }

        private void Record(ChangeKind kind, string[] path, Entry entry, Entry old)
        {
            if (before == null) return; // a primeira cópia é o próprio ponto de referência
            var stored = entry.Clone();
            stored.Overlay = null;
            if (stored.IsDirectory) stored.Blobs = new Hash256[0];
            changes.Add(new Change
            {
                Kind = kind, Path = path, Entry = stored, IsNew = kind == ChangeKind.Put && old == null,
                DeltaSize = (kind == ChangeKind.Delete ? 0 : entry.Size) - (old?.Size ?? 0),
                DeltaCount = (kind == ChangeKind.Delete ? 0 : entry.FileCount) - (old?.FileCount ?? 0)
            });
        }

        private Entry BackupItem(string full, string[] path, FoundItem item, Entry old) => item.IsDirectory
            ? BackupDirectory(full, path, item.Attributes, item.ModifiedUtc, old)
            : BackupFile(full, path, item, old);

        private Entry BackupDirectory(string full, string[] path, FileAttributes attributes, long modified, Entry old)
        {
            cancel.ThrowIfCancellationRequested();
            List<FoundItem> found;
            try
            {
                found = FileSystem.List(full);
                if (path.Length == 1) modified = Directory.GetLastWriteTimeUtc(FileSystem.Long(full)).ToFileTimeUtc();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Unreadable.Add(full);
                return KeepPrevious(full, old, e.Message);
            }

            if (old != null && !old.IsDirectory) { Record(ChangeKind.Delete, path, old, old); old = null; }
            var entry = new Entry { Name = path[path.Length - 1], IsDirectory = true, Attributes = attributes, ModifiedUtc = modified };
            if (old == null) Record(ChangeKind.Put, path, entry, null);

            var known = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            if (old != null) foreach (var e in Previous(() => repo.Children(old))) known[e.Name] = e;

            found.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
            var entries = new List<Entry>(found.Count);
            foreach (var item in found)
            {
                string child = Path.Combine(full, item.Name);
                if (IsExcludedItem(child, item.Name)) continue;
                known.TryGetValue(item.Name, out var previous);
                known.Remove(item.Name);
                var e = BackupItem(child, path.Concat(new[] { item.Name }).ToArray(), item, previous);
                if (e != null) entries.Add(e);
            }
            foreach (var gone in known.Values) Record(ChangeKind.Delete, path.Concat(new[] { gone.Name }).ToArray(), gone, gone);

            entry.Size = entries.Sum(e => e.Size);
            entry.FileCount = entries.Sum(e => e.FileCount);
            if (storeTrees) entry.Blobs = new[] { Store(Tree.Serialize(entries)) };
            return entry;
        }

        private Entry BackupFile(string full, string[] path, FoundItem item, Entry old)
        {
            cancel.ThrowIfCancellationRequested();
            if (old != null && old.IsDirectory) { Record(ChangeKind.Delete, path, old, old); old = null; }
            progress.Files++;
            progress.Current = full;
            report?.Invoke(progress);

            var entry = new Entry
            {
                Name = path[path.Length - 1], Attributes = item.Attributes, ModifiedUtc = item.ModifiedUtc, Size = item.Size, FileCount = 1
            };
            if (old != null && old.Size == item.Size && old.ModifiedUtc == item.ModifiedUtc && old.Blobs.All(repo.Contains))
            {
                entry.Blobs = old.Blobs;
                entry.Indirect = old.Indirect;
                progress.Bytes += item.Size;
                return entry;
            }
            if (FileSystem.IsCloudOnly(item.Attributes))
                return KeepPrevious(full, old, L.T("existe apenas na nuvem e não foi baixado", "is only in the cloud and was not downloaded"));

            var blobs = new List<Hash256>();
            try
            {
                using (var fs = FileSystem.OpenForBackup(full))
                {
                    entry.Size = Chunker.Split(fs, buffer, (b, start, count) =>
                    {
                        cancel.ThrowIfCancellationRequested();
                        blobs.Add(Destination(() => repo.Store(b, start, count, false)));
                        progress.Bytes += count;
                        report?.Invoke(progress);
                    });
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Unreadable.Add(full);
                return KeepPrevious(full, old, e.Message);
            }

            if (blobs.Count > InlineBlobs) { entry.Blobs = StoreList(blobs); entry.Indirect = true; }
            else entry.Blobs = blobs.ToArray();

            Record(old != null && old.SameContent(entry) ? ChangeKind.Touch : ChangeKind.Put, path, entry, old);
            return entry;
        }
        /// <summary>Guarda listas longas de blocos em pedaços também definidos pelo conteúdo, para que elas próprias virem delta.</summary>
        private Hash256[] StoreList(List<Hash256> blobs)
        {
            var lists = new List<Hash256>();
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                for (int i = 0; i < blobs.Count; i++)
                {
                    blobs[i].Write(w);
                    bool cut = (blobs[i].Prefix & 0x1FF) == 0 || ms.Length >= 4096 * Hash256.Size || i == blobs.Count - 1;
                    if (!cut) continue;
                    w.Flush();
                    lists.Add(Store(ms.ToArray()));
                    ms.SetLength(0);
                }
            }
            return lists.ToArray();
        }

        /// <summary>Item ilegível agora: mantém a versão do snapshot anterior, para ele não sumir da linha do tempo.</summary>
        private Entry KeepPrevious(string path, Entry old, string reason)
        {
            bool usable = old != null && old.Blobs.All(repo.Contains);
            Warnings.Add(path + ": " + reason + (usable ? L.T(" (mantida a versão anterior)", " (previous version kept)") : ""));
            if (!usable) return null;
            return storeTrees ? Materialize(old) : old;
        }

        /// <summary>Transforma em árvore gravada uma pasta que só existe como snapshot mais alterações.</summary>
        private Entry Materialize(Entry e)
        {
            if (!e.IsDirectory || (e.Overlay == null && e.Blobs.Length > 0)) return e;
            var items = Previous(() => repo.Children(e)).Select(Materialize).OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
            var stored = e.Clone();
            stored.Overlay = null;
            stored.Blobs = new[] { Store(Tree.Serialize(items)) };
            return stored;
        }

        /// <summary>O caminho, ou alguma pasta acima dele, está fora do que se copia?</summary>
        public bool IsExcluded(string path)
        {
            string source = config.Sources.FirstOrDefault(s => Config.IsInside(path, s));
            if (source == null || ownFolders.Any(f => Config.IsInside(path, f) && !Config.IsInside(source, f))) return true;
            string full = source;
            foreach (var name in path.Substring(Math.Min(path.Length, source.TrimEnd('\\').Length)).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                full = Path.Combine(full, name);
                if (IsExcludedItem(full, name)) return true;
            }
            return false;
        }

        private bool IsExcludedItem(string path, string name) =>
            nameRules.Any(r => r.IsMatch(name)) || pathRules.Any(r => r.IsMatch(path)) ||
            ownFolders.Any(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));

        private T Previous<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception e) when (e is InvalidDataException || (e is FileNotFoundException && Repository.Exists(repo.Root))) { throw new DamagedHistoryException(e); }
            catch (IOException e) { throw new DestinationException(e); }
        }

        private Hash256 Store(byte[] data) => Destination(() => repo.Store(data, 0, data.Length, true));

        private static void Destination(Action a) => Destination(() => { a(); return 0; });
        private static T Destination<T>(Func<T> f)
        {
            try { return f(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { throw new DestinationException(e); }
        }
    }
}
