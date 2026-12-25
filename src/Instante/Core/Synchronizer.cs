using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace Instante.Core
{
    /// <summary>
    /// Deixa os dois destinos com a mesma linha do tempo. Enquanto envia, só lê a pasta local, sem travá-la: o registro
    /// das alterações não espera pela rede. Interromper em qualquer ponto é seguro: a próxima vez continua dali.
    /// </summary>
    internal static class Synchronizer
    {
        private const long LocalReserve = 5L * 1024 * 1024 * 1024;

        private static string PairName(Config config) => config.Local + "|" + config.Network;

        /// <summary>Quantas alterações do destino em uso ainda não foram sincronizadas.</summary>
        public static int Pending(Config config, KeyValues state, History history)
        {
            if (!config.HasPair || history == null) return 0;
            var last = state.Get("syncpair") == PairName(config) ? BackupRunner.ParseTime(state.Get("lastsync")) : DateTime.MinValue;
            return history.Snapshots.Count(s => s.TimeUtc > last && (s.HasChanges || s.Manual)) +
                   history.Commits.Where(c => c.TimeUtc > last).Sum(c => c.Visible.Count()) + state.GetAll("deleted").Count();
        }

        public static int Run(CancellationToken cancel)
        {
            var config = Config.Load();
            if (!config.HasPair) return BackupRunner.Ok;
            var clock = Stopwatch.StartNew();
            string started = BackupRunner.Now();
            try
            {
                string away = config.Destinations.FirstOrDefault(d => !BackupRunner.IsAvailable(d));
                if (away != null) return Away(away);
                BackupRunner.WaitForMaintenance(cancel);
                using (var local = BackupRunner.OpenOrCreate(config.Local))
                using (var network = BackupRunner.OpenOrCreate(config.Network))
                {
                    try { network.Lock(); }
                    catch (RepositoryBusyException) { throw new IOException(L.T("O backup na rede está em uso por outro programa, ou as duas pastas são a mesma.", "The network backup is in use by another program, or both folders are the same.")); }

                    ShareAdoptions(local, network, cancel);
                    network.SaveSettings(config, config.NetworkLimit);
                    var state = AppPaths.Read(AppPaths.State);
                    var deleted = new HashSet<string>(state.GetAll("deleted"));
                    var here = new History(local);
                    var there = new History(network);
                    // O período vale para a união dos dois; o limite de espaço, para cada um. Nada é copiado para ser apagado em seguida.
                    var floor = config.Retention.Floor(here.Snapshots.Concat(there.Snapshots).Where(s => !deleted.Contains(s.Id)), DateTime.UtcNow);

                    var p = new BackupProgress();
                    var send = new Batch(here, there, Max(floor, BackupRunner.SpaceFloor(network, config.NetworkLimit, state)), deleted);
                    var fetch = new Batch(there, here, Max(floor, BackupRunner.SpaceFloor(local, config.LocalLimit, state)), deleted);
                    p.ExpectedFiles = send.Work + fetch.Work;
                    var write = BackupRunner.ProgressWriter(Job.Sync);

                    int damaged = Transfer(local, network, send, p, write, null, cancel, action => action());
                    bool full = false;
                    if (fetch.Work > 0)
                    {
                        try
                        {
                            damaged += Transfer(network, local, fetch, p, write, config.Local, cancel, action =>
                            {
                                using (var turn = BackupRunner.TakeTurn(TimeSpan.FromMinutes(10), cancel))
                                {
                                    if (turn == null) throw new RepositoryBusyException();
                                    local.Lock(true);
                                    try { action(); }
                                    finally { local.Unlock(); }
                                }
                            });
                        }
                        catch (LocalSpaceException) { full = true; }
                    }

                    foreach (var s in there.Snapshots.Where(s => deleted.Contains(s.Id))) network.DeleteSnapshot(s);
                    var leftovers = here.Snapshots.Where(s => deleted.Contains(s.Id)).ToList();
                    if (leftovers.Count > 0)
                        using (BackupRunner.TakeTurn(TimeSpan.FromMinutes(10), cancel))
                            foreach (var s in leftovers) local.DeleteSnapshot(s);

                    AppPaths.UpdateState(s =>
                    {
                        // Preserva exclusões pedidas durante a sincronização.
                        var later = s.GetAll("deleted").Where(d => !deleted.Contains(d)).ToList();
                        s.Remove("deleted");
                        foreach (var d in later) s.Add("deleted", d);
                        if (deleted.Count > 0) { s.Set("cleanup-" + network.Id, 1); s.Set("cleanup-" + local.Id, 1); }
                        s.Set("syncerror", damaged == 0 ? "" : damaged + L.T(" registro(s) com dados danificados não puderam ser sincronizados. Use Mais > Verificar integridade.", " record(s) with damaged data could not be synced. Use More > Check integrity."));
                        s.Set("syncpair", PairName(config));
                        s.Set("lastsync", started);
                        s.Set("away", "");
                        // Registros intercalados com os daqui: um ponto de referência novo refaz os totais.
                        if (fetch.Count > 0) s.Set("checkpoint-" + local.Id, 1);
                        if (send.Count > 0) s.Set("checkpoint-" + network.Id, 1);
                        s.Set("lastrun", BackupRunner.Now());
                    });
                    if (send.Count + fetch.Count > 0)
                        Log.Write(L.T($"Sincronização concluída em {clock.Elapsed.TotalSeconds:0} s: {send.Count} registro(s) enviado(s) à rede, ", $"Sync finished in {clock.Elapsed.TotalSeconds:0} s: {send.Count} record(s) sent to the network, ") +
                                  (full ? L.T("histórico da rede não trazido por falta de espaço na pasta local", "network history not fetched because the local folder lacks space") : fetch.Count + L.T(" trazido(s) da rede", " fetched from the network")) +
                                  "; " + Format.Size(p.Bytes) + L.T(" transferidos", " transferred"));

                    try { if (!BackupRunner.IsRunning(Job.Verify)) BackupRunner.Maintain(network, config, config.Network, cancel); }
                    catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException) { Log.Write(L.T("Falha ao remover o histórico antigo da rede: ", "Could not remove old history from the network: ") + e.Message); }
                }
                return BackupRunner.Ok;
            }
            catch (OperationCanceledException)
            {
                Log.Write(L.T("Sincronização interrompida; continua na próxima vez.", "Sync interrupted; it will continue next time."));
                return BackupRunner.Canceled;
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                string away = config.Destinations.FirstOrDefault(d => !BackupRunner.IsAvailable(d));
                if (away != null) return Away(away);
                if (AppPaths.Read(AppPaths.State).Get("syncerror") != e.Message) Log.Write(L.T("Falha na sincronização: ", "Sync failed: ") + (e is IOException ? e.Message : e.ToString()));
                AppPaths.UpdateState(s => { s.Set("syncerror", e.Message); s.Set("lastrun", BackupRunner.Now()); });
                return BackupRunner.Failed;
            }
        }

        /// <summary>Os dois lados precisam traduzir os caminhos antigos do mesmo jeito, antes de trocarem registros.</summary>
        private static void ShareAdoptions(Repository local, Repository network, CancellationToken cancel)
        {
            var all = local.Adoptions.Concat(network.Adoptions).GroupBy(a => a.Id).Select(g => g.First()).ToList();
            if (network.Adoptions.Count < all.Count) network.SetAdoptions(all);
            if (local.Adoptions.Count == all.Count) return;
            using (var turn = BackupRunner.TakeTurn(TimeSpan.FromMinutes(10), cancel))
            {
                if (turn == null) throw new RepositoryBusyException();
                local.Lock(true);
                try { local.SetAdoptions(all); }
                finally { local.Unlock(); }
            }
        }

        private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

        public static int Away(string destination)
        {
            if (AppPaths.Read(AppPaths.State).Get("away") != destination) Log.Write(L.T("Sincronização adiada, destino indisponível no momento: ", "Sync postponed, destination currently unavailable: ") + destination);
            AppPaths.UpdateState(s => { s.Set("syncerror", ""); s.Set("away", destination); s.Set("lastrun", BackupRunner.Now()); });
            return BackupRunner.Ok;
        }

        /// <summary>O que um lado tem e falta no outro.</summary>
        private sealed class Batch
        {
            public readonly List<Snapshot> Snapshots;
            public readonly List<Commit> Commits;

            public Batch(History from, History to, DateTime floor, HashSet<string> deleted)
            {
                var snapshots = new HashSet<string>(to.Snapshots.Select(s => s.Id).Concat(deleted));
                var commits = new HashSet<DateTime>(to.Commits.Select(c => c.TimeUtc));
                Snapshots = from.Snapshots.Where(s => (s.TimeUtc >= floor || s.Manual) && !snapshots.Contains(s.Id)).Reverse().ToList();
                Commits = from.Commits.Where(c => c.TimeUtc >= floor && !commits.Contains(c.TimeUtc)).Reverse().ToList();
            }

            public int Count => Snapshots.Count + Commits.Count;
            public long Work => Snapshots.Sum(s => s.Files) + Commits.Sum(c => (long)c.Changes.Count);
        }

        private sealed class LocalSpaceException : Exception { }

        /// <summary>
        /// Envia do mais novo ao mais antigo, para o mais importante ficar protegido antes; o ponto de referência atual vai
        /// primeiro. Devolve quantos registros ficaram de fora por terem dados danificados na origem.
        /// </summary>
        private static int Transfer(Repository from, Repository to, Batch batch, BackupProgress p, Action<BackupProgress> write, string guarded,
            CancellationToken cancel, Action<Action> locked)
        {
            int damaged = 0;
            long nextCheck = p.Bytes;
            var seen = new HashSet<Hash256>();
            Action<long, long> report = (files, bytes) =>
            {
                p.Files += files;
                p.Bytes += bytes;
                write(p);
                // Trazer histórico da rede não pode encher o disco e impedir as próximas gravações locais.
                if (guarded == null || p.Bytes < nextCheck) return;
                nextCheck = p.Bytes + 64 * 1024 * 1024;
                if (!FileSystem.IsNetworkPath(guarded) && new DriveInfo(Path.GetPathRoot(guarded)).AvailableFreeSpace < LocalReserve) throw new LocalSpaceException();
            };
            Func<Action, bool> attempt = action =>
            {
                try { locked(action); return true; }
                catch (Exception e) when ((e is InvalidDataException || e is FileNotFoundException) && Repository.Exists(from.Root) && Repository.Exists(to.Root))
                {
                    Log.Write(L.T("Registro não sincronizado: ", "Record not synced: ") + e.Message);
                    return false;
                }
            };

            var snapshots = batch.Snapshots;
            if (snapshots.Count > 0 && !attempt(() => to.Import(from, snapshots[0], seen, report, cancel))) damaged++;
            for (int i = 0; i < batch.Commits.Count; i += 200)
            {
                var part = batch.Commits.GetRange(i, Math.Min(200, batch.Commits.Count - i));
                if (attempt(() => to.Import(from, part, report, cancel))) continue;
                foreach (var c in part) if (!attempt(() => to.Import(from, new[] { c }, report, cancel))) damaged++;
            }
            foreach (var s in snapshots.Skip(1)) if (!attempt(() => to.Import(from, s, seen, report, cancel))) damaged++;
            return damaged;
        }
    }
}
