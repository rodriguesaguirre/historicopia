using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Instante.Core
{
    /// <summary>
    /// Recuperação em um computador novo: devolve as pastas do backup, talvez em outros caminhos, e passa a continuar aquele
    /// mesmo backup daqui. O histórico não é copiado nem regravado: o backup só anota para onde cada pasta mudou.
    /// </summary>
    internal sealed class Recovery : IDisposable
    {
        private static readonly Dictionary<string, Environment.SpecialFolder> Libraries = new Dictionary<string, Environment.SpecialFolder>(StringComparer.OrdinalIgnoreCase)
        {
            { "Documents", Environment.SpecialFolder.MyDocuments }, { "Documentos", Environment.SpecialFolder.MyDocuments },
            { "Desktop", Environment.SpecialFolder.DesktopDirectory }, { "Área de Trabalho", Environment.SpecialFolder.DesktopDirectory },
            { "Pictures", Environment.SpecialFolder.MyPictures }, { "Imagens", Environment.SpecialFolder.MyPictures },
            { "Music", Environment.SpecialFolder.MyMusic }, { "Músicas", Environment.SpecialFolder.MyMusic },
            { "Videos", Environment.SpecialFolder.MyVideos }, { "Vídeos", Environment.SpecialFolder.MyVideos }
        };

        public Repository Repo { get; }
        public History History { get; }
        /// <summary>As pastas como estavam na última alteração guardada.</summary>
        public List<Entry> Roots { get; private set; }

        private Recovery(Repository repo)
        {
            Repo = repo;
            History = new History(repo);
            Roots = History.Now().Roots();
        }

        public static Recovery Open(string root)
        {
            var repo = Repository.Open(root, AppPaths.Cache);
            try { return new Recovery(repo); }
            catch { repo.Dispose(); throw; }
        }

        /// <summary>Backups que há em uma pasta: ela própria, ou um por computador dentro dela.</summary>
        public static List<string> Find(string folder)
        {
            if (Repository.Exists(folder)) return new List<string> { folder };
            var list = new List<string>();
            foreach (var parent in new[] { folder, Path.Combine(folder, AppPaths.FileName) }.Concat(AppPaths.FormerNames.Select(n => Path.Combine(folder, n))))
            {
                try { if (Directory.Exists(parent)) list.AddRange(Directory.GetDirectories(parent).Where(Repository.Exists)); }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
            return list;
        }

        /// <summary>Onde uma pasta do computador antigo deve ficar neste.</summary>
        public static string Suggest(string old)
        {
            if (old.StartsWith(@"\\")) return old;
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var user = Regex.Match(old, @"^[a-z]:\\Users\\([^\\]+)(\\.*)?$", RegexOptions.IgnoreCase);
            if (user.Success && !user.Groups[1].Value.Equals("Public", StringComparison.OrdinalIgnoreCase))
            {
                if (Config.IsInside(old, profile) && Directory.Exists(old)) return old;
                var parts = user.Groups[2].Value.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                int at = parts.Length > 0 && parts[0].StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                if (parts.Length > at && Libraries.TryGetValue(parts[at], out var library))
                {
                    string here = Environment.GetFolderPath(library);
                    if (here.Length > 0) return Path.Combine(new[] { here }.Concat(parts.Skip(at + 1)).ToArray());
                }
                return Path.Combine(new[] { profile }.Concat(parts).ToArray());
            }
            string drive = Path.GetPathRoot(old), rest = old.Substring(drive.Length);
            try
            {
                var info = new DriveInfo(drive);
                if (info.IsReady && info.DriveType != DriveType.CDRom) return old;
            }
            catch (ArgumentException) { }
            return rest.Length == 0 ? Path.Combine(profile, drive.Substring(0, 1)) : Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), rest);
        }

        /// <summary>Sugestões para todas, sem repetir caminho.</summary>
        public static List<string> Suggest(IEnumerable<string> all)
        {
            var result = new List<string>();
            foreach (var old in all)
            {
                string first = Suggest(old), path = first;
                for (int i = 2; result.Contains(path, StringComparer.OrdinalIgnoreCase); i++) path = first.TrimEnd('\\') + " (" + i + ")";
                result.Add(path);
            }
            return result;
        }

        /// <summary>O que impede de usar estes caminhos, ou null.</summary>
        public string Problem(IDictionary<string, string> targets)
        {
            if (targets.Count == 0) return L.T("Marque pelo menos uma pasta para recuperar.", "Select at least one folder to recover.");
            var all = targets.Values.ToList();
            for (int i = 0; i < all.Count; i++)
            {
                if (Config.IsInside(Repo.Root, all[i]) && Config.IsInside(all[i], Repo.Root)) return L.T("A pasta do backup não pode receber os arquivos: ", "The backup folder cannot receive the files: ") + all[i];
                if (Config.IsInside(all[i], Repo.Root)) return L.T("Esta pasta fica dentro do próprio backup: ", "This folder is inside the backup itself: ") + all[i];
                for (int j = 0; j < all.Count; j++)
                    if (i != j && Config.IsInside(all[i], all[j])) return L.T("Cada pasta precisa ir para um lugar próprio, uma fora da outra:\n", "Each folder needs its own location, not one inside another:\n") + all[i] + "\n" + all[j];
            }
            string left = Roots.Select(r => r.Name).FirstOrDefault(n => !targets.ContainsKey(n) && all.Contains(n, StringComparer.OrdinalIgnoreCase));
            return left == null ? null : L.T("Este caminho é o de outra pasta do backup, que não está marcada: ", "This path belongs to another folder in the backup that is not selected: ") + left;
        }

        /// <summary>
        /// Reserva o backup, para o computador antigo não gravar nele durante a recuperação, e prepara as pastas de destino:
        /// melhor falhar aqui do que no meio.
        /// </summary>
        public void Begin(IDictionary<string, string> targets)
        {
            Watcher.Stop(); // não faz sentido copiar para o backup atual o que está sendo recuperado
            BackupRunner.Stop(Job.Scan);
            BackupRunner.Stop(Job.Sync);
            Repo.Lock();
            History.Refresh();
            Roots = History.Now().Roots();
            foreach (var t in targets.Values) StorePackage.CheckWritable(t);
            foreach (var t in targets.Values) Directory.CreateDirectory(FileSystem.Long(t));
        }

        /// <summary>O que restaurar e onde.</summary>
        public List<KeyValuePair<Entry, string>> Items(IDictionary<string, string> targets) =>
            Roots.Where(r => targets.ContainsKey(r.Name)).Select(r => new KeyValuePair<Entry, string>(r, targets[r.Name])).ToList();

        /// <summary>
        /// Com os arquivos no lugar, este computador passa a continuar o backup. Só chamar depois da restauração: o que
        /// faltar nas pastas será registrado como excluído. Encerra o acesso ao backup.
        /// </summary>
        public void Finish(IDictionary<string, string> targets)
        {
            var settings = Repo.ReadSettings();
            var time = History.NextTime();
            var step = new Adoption { Id = Guid.NewGuid().ToString("N"), TimeUtc = time, Computer = AppPaths.Computer };
            foreach (var t in targets) if (!string.Equals(t.Key, t.Value, StringComparison.OrdinalIgnoreCase)) step.Moves.Add(t);

            // Nesta ordem, uma interrupção no meio só exige repetir a recuperação, que pula o que já está igual.
            AppPaths.UpdateState(s => s.Add("adoption", step.Id));
            Repo.SetAdoptions(Repo.Adoptions.Concat(new[] { step }));

            var c = Config.Load();
            bool configured = c.IsComplete;
            var sources = targets.Values.ToList();
            sources.AddRange(c.Sources.Where(s => !targets.Values.Any(t => Config.IsInside(s, t) || Config.IsInside(t, s))).ToList());
            c.Sources = sources;
            long limit = settings.GetLong("limit");
            bool network = FileSystem.IsNetworkPath(Repo.Root);
            c.Local = network ? "" : Repo.Root;
            c.Network = network ? Repo.Root : "";
            c.LocalLimit = network ? 0 : limit;
            c.NetworkLimit = network ? limit : 0;
            c.Automatic = true;
            if (settings.Get("months") != null)
            {
                var rules = settings.GetAll("exclude").ToList();
                c.Exclusions = configured ? c.Exclusions.Union(rules, StringComparer.OrdinalIgnoreCase).ToList() : rules;
                c.Retention.Months = (int)settings.GetLong("months");
            }
            else
            {
                // Sem saber o período usado antes, não pode apagar histórico por conta própria.
                var oldest = History.Snapshots.Select(s => s.TimeUtc).Concat(History.Commits.Take(1).Select(x => x.TimeUtc)).DefaultIfEmpty(DateTime.UtcNow).Min();
                c.Retention.Months = oldest < DateTime.UtcNow.AddMonths(-6) ? 0 : 6;
            }
            string root = Repo.Root;
            Repo.Dispose();
            c.Save();
            AppPaths.UpdateState(s =>
            {
                foreach (var key in new[] { "error", "syncerror", "away" }) s.Set(key, "");
                s.Set("offline", 0);
                foreach (var key in new[] { "deleted", "syncpair", "lastsync" }) s.Remove(key);
                if (!s.GetAll("repository").Contains(root, StringComparer.OrdinalIgnoreCase)) s.Add("repository", root);
                s.Set("lastrun", BackupRunner.Now());
            });
            Log.Write(L.T("Backup de ", "Backup at ") + root + L.T(" recuperado neste computador (", " recovered on this computer (") + targets.Count + L.T(" pasta(s)).", " folder(s))."));
        }

        public void Dispose() => Repo.Dispose();
    }
}
