using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Instante.Core
{
    internal enum ConflictChoice { Overwrite, KeepBoth, Skip }

    /// <summary>Recupera arquivos e pastas de um snapshot.</summary>
    internal sealed class Restorer
    {
        private const FileAttributes Restorable =
            FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;

        private readonly Repository repo;
        private readonly DateTime snapshotTime;
        private readonly CancellationToken cancel;

        /// <summary>Decide o que fazer quando já existe um arquivo diferente no destino.</summary>
        public Func<string, Entry, ConflictChoice> OnConflict = (path, e) => ConflictChoice.KeepBoth;
        public Action<string, long> OnProgress;

        public int Restored { get; private set; }
        public int Skipped { get; private set; }
        public int AlreadyEqual { get; private set; }
        public List<string> Errors { get; } = new List<string>();

        public Restorer(Repository repo, DateTime snapshotTime, CancellationToken cancel)
        {
            this.repo = repo;
            this.snapshotTime = snapshotTime;
            this.cancel = cancel;
        }

        public void Restore(Entry entry, string target)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                StorePackage.CheckWritable(target);
                if (entry.IsDirectory) RestoreDirectory(entry, target);
                else RestoreFile(entry, target);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException)
            {
                Errors.Add(target + ": " + e.Message);
                // Disco cheio ou backup fora do ar: insistir só daria o mesmo erro em cada arquivo.
                int code = e.HResult & 0xFFFF;
                if (e is IOException && (code == 112 || code == 39)) throw new DestinationException(e);
                if (e is IOException && !Repository.Exists(repo.Root)) throw new DestinationException(new IOException(L.T("o backup deixou de responder.", "the backup stopped responding."), e));
            }
        }

        private void RestoreDirectory(Entry entry, string target)
        {
            string path = FileSystem.Long(target);
            bool isNew = !Directory.Exists(path);
            var items = repo.Children(entry);
            Directory.CreateDirectory(path);
            foreach (var e in items) Restore(e, Path.Combine(target, e.Name));
            if (!isNew) return;
            File.SetAttributes(path, FileAttributes.Directory | (entry.Attributes & Restorable));
            Directory.SetLastWriteTimeUtc(path, DateTime.FromFileTimeUtc(entry.ModifiedUtc));
        }

        private void RestoreFile(Entry entry, string target)
        {
            var existing = new FileInfo(FileSystem.Long(target));
            if (existing.Exists)
            {
                if (existing.Length == entry.Size && existing.LastWriteTimeUtc.ToFileTimeUtc() == entry.ModifiedUtc)
                {
                    AlreadyEqual++;
                    OnProgress?.Invoke(target, entry.Size);
                    return;
                }
                switch (OnConflict(target, entry))
                {
                    case ConflictChoice.Skip:
                        Skipped++;
                        OnProgress?.Invoke(target, entry.Size);
                        return;
                    case ConflictChoice.KeepBoth:
                        target = FreeName(target);
                        break;
                }
            }
            else Directory.CreateDirectory(FileSystem.Long(Path.GetDirectoryName(target)));

            // O arquivo atual só é trocado depois que a cópia inteira foi gravada e conferida.
            string tmp = Path.Combine(Path.GetDirectoryName(target), "~" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                WriteContent(entry, tmp);
                if (File.Exists(FileSystem.Long(target))) File.SetAttributes(FileSystem.Long(target), FileAttributes.Normal);
                FileSystem.MoveReplace(tmp, target);
            }
            catch
            {
                FileSystem.TryDelete(tmp);
                throw;
            }
            File.SetAttributes(FileSystem.Long(target), entry.Attributes & Restorable);
            Restored++;
        }

        /// <summary>Grava o conteúdo em um arquivo novo, com a data original.</summary>
        public void WriteContent(Entry entry, string path)
        {
            using (var fs = new FileStream(FileSystem.Long(path), FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                foreach (var h in repo.ContentBlobs(entry))
                {
                    cancel.ThrowIfCancellationRequested();
                    var data = repo.Read(h);
                    fs.Write(data, 0, data.Length);
                    OnProgress?.Invoke(path, data.Length);
                }
                if (fs.Length != entry.Size) throw new InvalidDataException(L.T("O arquivo recuperado ficou com tamanho diferente do original.", "The restored file has a different size from the original."));
            }
            File.SetLastWriteTimeUtc(FileSystem.Long(path), DateTime.FromFileTimeUtc(entry.ModifiedUtc));
        }

        private string FreeName(string target)
        {
            string dir = Path.GetDirectoryName(target), ext = Path.GetExtension(target);
            string stem = Path.GetFileNameWithoutExtension(target) + " (" + snapshotTime.ToString("yyyy-MM-dd HH'h'mm") + ")";
            string path = Path.Combine(dir, stem + ext);
            for (int i = 2; File.Exists(FileSystem.Long(path)) || Directory.Exists(FileSystem.Long(path)); i++)
                path = Path.Combine(dir, stem + " " + i + ext);
            return path;
        }
    }
}
