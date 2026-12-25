using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Instante.Core
{
    internal enum Job { Scan, Sync, Verify }

    /// <summary>
    /// Tarefas avulsas, cada uma em um processo próprio: varredura única, sincronização e verificação. O registro
    /// contínuo é do Watcher. A interface acompanha tudo pelos arquivos de estado e de progresso.
    /// </summary>
    internal static class BackupRunner
    {
        public const int Ok = 0, Failed = 1, Busy = 2, Canceled = 3;

        /// <summary>Os limites de espaço são em GB. Só os testes mudam a unidade.</summary>
        internal static long LimitUnit = 1L << 30;

        private static string MutexName(Job job) => @"Local\" + AppPaths.InstanceName(job.ToString().ToLowerInvariant());
        private static string CancelName(Job job) => MutexName(job) + "-cancel";
        private static string TurnName => @"Local\" + AppPaths.InstanceName("turn");

        public static bool IsRunning(Job job) => Exists(MutexName(job));

        internal static bool Exists(string mutex)
        {
            if (!Mutex.TryOpenExisting(mutex, out var m)) return false;
            m.Dispose();
            return true;
        }

        public static void RequestCancel(Job job)
        {
            if (EventWaitHandle.TryOpenExisting(CancelName(job), out var e)) using (e) e.Set();
        }

        /// <summary>Interrompe uma tarefa e espera ela parar, por no máximo 10 s.</summary>
        public static void Stop(Job job)
        {
            for (var clock = Stopwatch.StartNew(); IsRunning(job) && clock.Elapsed.TotalSeconds < 10; Thread.Sleep(100)) RequestCancel(job);
        }

        public static int Run(Job job)
        {
            using (new Mutex(false, MutexName(job), out bool created))
            {
                if (!created) return Busy;
                using (var cancelEvent = new EventWaitHandle(false, EventResetMode.ManualReset, CancelName(job)))
                using (var cts = new CancellationTokenSource())
                {
                    var wait = ThreadPool.RegisterWaitForSingleObject(cancelEvent, (s, t) => cts.Cancel(), null, -1, true);
                    try
                    {
                        if (job == Job.Verify) return Verify(cts.Token);
                        if (job == Job.Sync) return Synchronizer.Run(cts.Token);
                        using (var keeper = new Keeper()) return keeper.Scan(cts.Token);
                    }
                    finally
                    {
                        wait.Unregister(null);
                        FileSystem.TryDelete(AppPaths.Progress(job));
                    }
                }
            }
        }

        /// <summary>Vez de gravar no destino principal. São períodos curtos; null se não chegar a vez a tempo.</summary>
        public static IDisposable TakeTurn(TimeSpan patience, CancellationToken cancel = default(CancellationToken))
        {
            for (var clock = Stopwatch.StartNew(); ; Thread.Sleep(50))
            {
                cancel.ThrowIfCancellationRequested();
                var mutex = new Mutex(false, TurnName, out bool created);
                if (created) return mutex;
                mutex.Dispose();
                if (clock.Elapsed >= patience) return null;
            }
        }

        /// <summary>
        /// O destino responde? O Windows pode insistir por mais de um minuto em uma rede desligada, então
        /// desistimos após 15 s. Ainda assim é demorado: nunca chamar na thread da janela.
        /// </summary>
        public static bool IsAvailable(string folder)
        {
            var check = Task.Run(() => Directory.Exists(FileSystem.Long(folder)));
            return check.Wait(15000) && check.Result;
        }

        /// <summary>
        /// Quem lê um destino por muito tempo chama isto antes: a limpeza não começa enquanto houver uma sincronização ou
        /// verificação, então basta esperar a que já estiver em andamento.
        /// </summary>
        public static void WaitForMaintenance(CancellationToken cancel) => TakeTurn(TimeSpan.FromMinutes(30), cancel)?.Dispose();

        public static Repository OpenOrCreate(string destination)
        {
            string path = Config.ResolveRepository(destination);
            var known = AppPaths.Read(AppPaths.State).GetAll("repository").ToList();
            if (!Repository.Exists(path))
            {
                // Evita recomeçar do zero em silêncio se outra unidade assumiu a mesma letra.
                // O backup sumido pode ter sido criado com um nome antigo do programa.
                if (known.Intersect(Config.RepositoryCandidates(destination), StringComparer.OrdinalIgnoreCase).Any())
                    throw new IOException(L.T("O destino ", "The destination ") + destination + L.T(" está acessível, mas o backup que havia nele não foi encontrado. ", " is reachable, but the backup it held was not found. ") +
                                          L.T("Confira se é o disco certo; para começar um backup novo, confirme o destino nas Configurações.", "Check that it is the right disk; to start a new backup, confirm the destination in Settings."));
                Repository.Create(path);
            }
            if (!known.Contains(path, StringComparer.OrdinalIgnoreCase)) AppPaths.UpdateState(s => s.Add("repository", path));
            var repo = Repository.Open(path, AppPaths.Cache);
            var adopted = repo.Adoptions.LastOrDefault();
            if (adopted == null || AppPaths.Read(AppPaths.State).GetAll("adoption").Contains(adopted.Id)) return repo;
            repo.Dispose();
            throw new IOException(L.T("O backup em ", "The backup at ") + destination + L.T(" foi recuperado no computador ", " was recovered on computer ") + adopted.Computer + L.T(" em ", " on ") + adopted.TimeUtc.ToLocalTime().ToString("g") +
                                  L.T(" e agora é continuado por ele. Escolha outra pasta nas Configurações ou use Mais > Recuperar em um computador novo.", ", which now continues it. Choose another folder in Settings or use More > Recover on a new computer."));
        }

        /// <summary>Exclui uma cópia manual, herdada de uma versão antiga, a pedido do usuário. O espaço é liberado na próxima limpeza.</summary>
        public static void DeleteSnapshot(string repository, Snapshot snapshot)
        {
            using (var turn = TakeTurn(TimeSpan.FromSeconds(30)))
            {
                if (turn == null) throw new RepositoryBusyException();
                using (var repo = Repository.Open(repository, AppPaths.Cache))
                {
                    repo.Lock();
                    // Anota antes de excluir, para a sincronização excluir no outro destino em vez de trazer de volta.
                    bool pair = Config.Load().HasPair;
                    AppPaths.UpdateState(state =>
                    {
                        if (pair) state.Add("deleted", snapshot.Id);
                        MarkForCleanup(repo, state);
                    });
                    repo.DeleteSnapshot(snapshot);
                }
                Log.Write(L.T("Cópia de ", "Copy from ") + snapshot.Time.ToString("g") + L.T(" excluída pelo usuário.", " deleted by the user."));
            }
        }

        // ---------------------------------------------------------------- limpeza

        private static void MarkForCleanup(Repository repo, KeyValues state)
        {
            state.Set("cleanup-" + repo.Id, 1);
            state.Set("lastcleanup-" + repo.Id, "");
        }

        private static string FloorKey(Repository repo, long limit) => "floor-" + limit + "-" + repo.Id;

        /// <summary>Ponto até onde este destino já foi encurtado por falta de espaço: nada mais antigo volta para ele.</summary>
        public static DateTime SpaceFloor(Repository repo, long limitGb, KeyValues state) =>
            limitGb > 0 ? ParseTime(state.Get(FloorKey(repo, limitGb))) : DateTime.MinValue;

        /// <summary>
        /// Aplica o período e o limite de espaço e libera o que sobrou. Exige a trava do destino. O trabalho pesado
        /// acontece no máximo uma vez por dia, a menos que o limite tenha sido ultrapassado.
        /// </summary>
        public static void Maintain(Repository repo, Config config, string destination, CancellationToken cancel)
        {
            var state = AppPaths.Read(AppPaths.State);
            long limit = config.LimitFor(destination);
            string warning = "";
            bool dirty = RetentionPolicy.Trim(repo, config.Retention.Floor(repo.ListSnapshots(), DateTime.UtcNow));

            long before = repo.PackBytes(out int small);
            bool rested = (DateTime.UtcNow - ParseTime(state.Get("lastcleanup-" + repo.Id))).TotalHours >= 20;
            bool over = limit > 0 && before > limit * LimitUnit;
            bool trimmed = false;
            double density = 0.7;
            // Depois de um corte, só repete no dia seguinte ou se o backup tiver voltado a crescer.
            if (over && (rested || state.GetLong("tightlimit-" + repo.Id) != limit || before > state.GetLong("tight-" + repo.Id) + (limit * LimitUnit) / 20))
            {
                // Corta com folga, para não ter de repetir a cada alteração.
                var floor = repo.SpaceFloor((long)((limit * LimitUnit) * 0.8), out bool fits, cancel);
                RetentionPolicy.Trim(repo, floor);
                density = 0.95;
                // Chegou ao ponto de referência mais novo: só dá para cortar mais depois de criar outro.
                bool again = fits && floor > DateTime.MinValue && floor == repo.ListSnapshots()[0].TimeUtc;
                if (again) AppPaths.UpdateState(s => { s.Set("checkpoint-" + repo.Id, 1); s.Set("tightlimit-" + repo.Id, 0); });
                trimmed = !again;
                rested = dirty = true;
                if (floor > DateTime.MinValue)
                {
                    Log.Write(L.T("Limite de ", "Limit of ") + limit + L.T(" GB em ", " GB at ") + destination + L.T(": histórico anterior a ", ": history before ") + floor.ToLocalTime().ToString("g") + L.T(" removido.", " removed."));
                    AppPaths.UpdateState(s => s.Set(FloorKey(repo, limit), floor.ToString("o", CultureInfo.InvariantCulture)));
                }
                if (!fits) warning = L.T("O limite de ", "The limit of ") + limit + L.T(" GB em ", " GB at ") + destination + L.T(" quase não comporta a versão atual dos arquivos; aumente o limite nas Configurações.", " barely fits the current version of the files; increase the limit in Settings.");
                AppPaths.UpdateState(s => s.Set("spacewarning-" + repo.Id, warning));
            }
            else if (!over && !string.IsNullOrEmpty(state.Get("spacewarning-" + repo.Id)))
                AppPaths.UpdateState(s => s.Set("spacewarning-" + repo.Id, ""));

            dirty |= state.GetLong("cleanup-" + repo.Id) == 1 || small > 200;
            if (!dirty) return;
            if (!rested && small < 1000) { AppPaths.UpdateState(s => s.Set("cleanup-" + repo.Id, 1)); return; }
            repo.CollectGarbage(cancel, density);
            long after = repo.PackBytes(out _);
            Log.Write(L.T("Limpeza concluída em ", "Cleanup finished at ") + destination + ": " + Format.Size(Math.Max(0, before - after)) + L.T(" liberados.", " freed."));
            AppPaths.UpdateState(s =>
            {
                s.Set("cleanup-" + repo.Id, 0);
                s.Set("lastcleanup-" + repo.Id, Now());
                if (trimmed) { s.Set("tight-" + repo.Id, after); s.Set("tightlimit-" + repo.Id, limit); }
            });
        }

        // ---------------------------------------------------------------- verificação

        /// <summary>Só lê, então o registro das alterações continua durante a verificação.</summary>
        private static int Verify(CancellationToken cancel)
        {
            var config = Config.Load();
            string current = null;
            int result = Ok;
            string text;
            try
            {
                var available = config.Destinations.Where(IsAvailable).ToList();
                if (available.Count == 0) return Ok;
                WaitForMaintenance(cancel);
                int count = 0;
                foreach (var destination in available)
                {
                    current = destination;
                    using (var repo = Repository.Open(Config.ResolveRepository(destination)))
                    {
                        var write = ProgressWriter(Job.Verify);
                        var p = new BackupProgress();
                        var problems = repo.Verify((done, total) => { p.Files = done; p.ExpectedFiles = total; write(p); }, cancel);
                        foreach (var x in problems.Take(500)) Log.Write(L.T("Verificação de ", "Check of ") + destination + ": " + x);
                        count += problems.Count;
                    }
                }
                text = (count == 0
                    ? (available.Count > 1 ? L.T("Todos os dados dos dois destinos foram relidos e estão íntegros.", "All data in both destinations was read again and is intact.") : L.T("Todos os dados do backup foram relidos e estão íntegros.", "All backup data was read again and is intact."))
                    : L.T($"A verificação encontrou {count} problema(s). Veja o registro.", $"The check found {count} problem(s). See the log.")) +
                    string.Join("", config.Destinations.Except(available).Select(d => L.T(" Não verificado, por estar indisponível: ", " Not checked because it is unavailable: ") + d));
                if (count > 0) result = Failed;
            }
            catch (OperationCanceledException) { return Canceled; }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
            {
                if (current == null || !IsAvailable(current)) return Ok;
                text = L.T("Não foi possível verificar: ", "Could not check: ") + e.Message;
                result = Failed;
            }
            Log.Write(text);
            AppPaths.UpdateState(s => s.Set("verify", text));
            return result;
        }

        public static Action<BackupProgress> ProgressWriter(Job job)
        {
            var clock = Stopwatch.StartNew();
            long next = 0;
            return p =>
            {
                if (clock.ElapsedMilliseconds < next) return;
                next = clock.ElapsedMilliseconds + 500;
                var kv = new KeyValues();
                kv.Set("files", p.Files);
                kv.Set("expected", p.ExpectedFiles);
                kv.Set("bytes", p.Bytes);
                try { AppPaths.Write(AppPaths.Progress(job), kv); } catch (IOException) { }
            };
        }

        public static string Now() => DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        public static DateTime ParseTime(string s) =>
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : DateTime.MinValue;
    }

    /// <summary>Grava no melhor destino disponível e o mantém aberto entre gravações próximas.</summary>
    internal sealed class Keeper : IDisposable
    {
        private Repository repo;
        private History history;
        private string destination;

        /// <summary>O destino mudou (a pasta local sumiu ou voltou): convém varrer, porque o novo pode estar atrasado.</summary>
        public bool Switched { get; private set; }
        /// <summary>Na última tentativa, nenhum destino respondeu.</summary>
        public bool Offline { get; private set; }
        /// <summary>A última gravação registrou alguma alteração.</summary>
        public bool Changed { get; private set; }
        public bool IsOpen => repo != null;

        public int Scan(CancellationToken cancel)
        {
            try { return ScanOnce(cancel); }
            finally { FileSystem.TryDelete(AppPaths.Progress(Job.Scan)); }
        }

        private int ScanOnce(CancellationToken cancel)
        {
            var clock = Stopwatch.StartNew();
            return Work(TimeSpan.FromMinutes(2), false, cancel, config =>
            {
                string renew = "checkpoint-" + repo.Id;
                var engine = new BackupEngine(history, config, BackupRunner.ProgressWriter(Job.Scan), cancel) { Renew = AppPaths.Read(AppPaths.State).GetLong(renew) == 1 };
                var result = engine.Scan();
                if (engine.Renew) AppPaths.UpdateState(s => s.Set(renew, 0));
                foreach (var w in engine.Warnings.Take(500)) Log.Write(L.T("Aviso: ", "Warning: ") + w);
                if (result.Changes > 0)
                    Log.Write(L.T($"Varredura concluída em {clock.Elapsed.TotalSeconds:0} s: {result.Changes} alteraç{(result.Changes == 1 ? "ão" : "ões")}, {Format.Size(result.StoredBytes)} gravados",
                    $"Scan finished in {clock.Elapsed.TotalSeconds:0} s: {result.Changes} change{(result.Changes == 1 ? "" : "s")}, {Format.Size(result.StoredBytes)} written"));
                Done(engine, true);
                repo.SaveSettings(config, config.LimitFor(destination));
                Switched = false;

                // As versões já estão salvas; um problema na limpeza não as invalida. Quem lê o destino não pode ser surpreendido por ela.
                if (BackupRunner.IsRunning(Job.Sync) || BackupRunner.IsRunning(Job.Verify)) return;
                try { BackupRunner.Maintain(repo, config, destination, cancel); }
                catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
                {
                    Log.Write(L.T("Falha ao remover o histórico antigo: ", "Could not remove old history: ") + e.Message);
                }
            });
        }

        /// <summary>Registra só os caminhos indicados. Em "retry" ficam os que não puderam ser lidos agora.</summary>
        public int Save(IDictionary<string, bool> paths, Action<string, long> saved, CancellationToken cancel, out List<string> retry)
        {
            var unreadable = new List<string>();
            int result = Work(TimeSpan.Zero, true, cancel, config =>
            {
                var engine = new BackupEngine(history, config, null, cancel);
                unreadable = engine.Update(paths);
                foreach (var c in engine.Changes)
                    if (c.Kind == ChangeKind.Put && !c.Entry.IsDirectory) saved(string.Join("\\", new[] { c.Path[0].TrimEnd('\\') }.Concat(c.Path.Skip(1))), c.Entry.Size);
                Done(engine, false);
            });
            retry = result == BackupRunner.Ok ? unreadable : paths.Keys.ToList();
            return result;
        }

        private void Done(BackupEngine engine, bool scanned)
        {
            Changed = engine.Saved != null;
            if (!scanned && engine.Saved == null) return;
            AppPaths.UpdateState(s =>
            {
                s.Set("lastsuccess", BackupRunner.Now());
                s.Set("error", "");
                s.Set("offline", 0);
                if (scanned) s.Set("warnings", engine.Warnings.Count);
                if (engine.Saved != null) s.Set("lastchange", engine.Saved.TimeUtc.ToString("o", CultureInfo.InvariantCulture));
                s.Set("lastrun", BackupRunner.Now());
            });
        }

        private int Work(TimeSpan patience, bool quick, CancellationToken cancel, Action<Config> action)
        {
            var config = Config.Load();
            string target = null;
            Offline = Changed = false;
            using (var turn = BackupRunner.TakeTurn(patience, cancel))
            {
                if (turn == null) return BackupRunner.Busy;
                try
                {
                    if (!config.IsComplete) throw new IOException(L.T("Escolha as pastas e o destino nas Configurações.", "Choose the folders and the destination in Settings."));
                    target = config.Destinations.FirstOrDefault(BackupRunner.IsAvailable);
                    if (target == null) return Away(config);
                    if (repo != null && (target != destination || !Repository.Exists(repo.Root))) Close();
                    if (repo == null)
                    {
                        if (destination != null && target != destination)
                        {
                            Switched = true;
                            if (target != config.Destinations[0]) Log.Write(L.T("Pasta local indisponível; gravando direto em ", "Local folder unavailable; writing directly to ") + target);
                        }
                        repo = BackupRunner.OpenOrCreate(target);
                        destination = target;
                    }
                    repo.Lock(quick);
                    try
                    {
                        if (history == null) history = new History(repo, true); else history.Refresh();
                        action(config);
                    }
                    finally { repo.Unlock(); }
                    return BackupRunner.Ok;
                }
                catch (OperationCanceledException) { Close(); return BackupRunner.Canceled; }
                catch (RepositoryBusyException) { return BackupRunner.Busy; }
                catch (RepositoryChangedException) { Close(); return BackupRunner.Busy; } // abre de novo na próxima
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    Close();
                    // Caiu durante a gravação? O que já foi gravado fica para a próxima vez.
                    if (target != null && !BackupRunner.IsAvailable(target)) return Away(config);
                    string old = AppPaths.Read(AppPaths.State).Get("error");
                    if (old != e.Message) Log.Write(L.T("Falha no backup: ", "Backup failed: ") + (e is IOException || e is DestinationException ? e.Message : e.ToString()));
                    AppPaths.UpdateState(s => { s.Set("error", e.Message); s.Set("lastrun", BackupRunner.Now()); });
                    return BackupRunner.Failed;
                }
            }
        }

        /// <summary>NAS desligado ou disco desconectado é situação normal, não falha: tenta de novo depois.</summary>
        private int Away(Config config)
        {
            Offline = true;
            if (AppPaths.Read(AppPaths.State).GetLong("offline") == 0) Log.Write(L.T("Destino indisponível no momento: ", "Destination currently unavailable: ") + string.Join(L.T(" e ", " and "), config.Destinations));
            AppPaths.UpdateState(s => { s.Set("error", ""); s.Set("offline", 1); s.Set("lastrun", BackupRunner.Now()); });
            return BackupRunner.Busy;
        }

        /// <summary>Solta o índice e os arquivos do destino.</summary>
        public void Close()
        {
            try { repo?.Dispose(); } catch (IOException) { }
            repo = null;
            history = null;
        }

        public void Dispose() => Close();
    }

    internal static class Format
    {
        public static string Size(long bytes)
        {
            string[] units = { "bytes", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return u == 0 ? bytes + " bytes" : v.ToString(v < 10 ? "0.0" : "0") + " " + units[u];
        }
    }
}
