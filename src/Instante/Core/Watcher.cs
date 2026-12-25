using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Instante.Core
{
    /// <summary>
    /// Processo residente. O Windows avisa quando algo muda nas pastas e uma nova versão é registrada assim que o arquivo
    /// sossega. Entre uma alteração e outra ele fica parado, sem consultar o disco. Uma varredura ao iniciar e a cada
    /// hora cobre o que tiver mudado sem aviso.
    /// </summary>
    internal sealed class Watcher : IDisposable
    {
        private const long Second = 1000, Minute = 60 * Second, Never = long.MaxValue;
        private const long Quiet = 2 * Second;             // sem novas gravações por este tempo: o salvamento terminou
        private const long Longest = 10 * Minute;          // arquivo que não para de mudar: uma versão a cada tanto
        private const long LargeFile = 64L * 1024 * 1024;  // arquivos grandes: intervalo mínimo entre versões
        private const long LargeInterval = 10 * Minute;
        private const int BusyVersions = 30;               // versões em uma hora a partir das quais o intervalo aumenta
        private const long BusyInterval = 5 * Minute;
        private const long SyncDelay = 5 * Minute;
        private const int MaxPending = 50000;              // acima disto, uma varredura é mais barata

        private sealed class Pending
        {
            public long First, Last, NotBefore;
            public bool Structural;
            public int Attempts;
        }

        private sealed class Saved
        {
            public readonly Queue<long> Times = new Queue<long>();
            public long Last, Size;
        }

        private static string Name => @"Local\" + AppPaths.InstanceName("watch");
        private static string StopName => Name + "-stop";
        private static string WakeName => Name + "-wake";

        /// <summary>Identifica este programa e esta versão, para a interface trocar um monitor antigo.</summary>
        private static string Stamp
        {
            get
            {
                // Pela pasta, e não pelo arquivo: no pacote da Store, o mesmo programa tem dois nomes.
                var program = typeof(Watcher).Assembly;
                return Path.GetDirectoryName(program.Location) + "|" + program.ManifestModule.ModuleVersionId;
            }
        }

        public static bool IsRunning => BackupRunner.Exists(Name);
        public static bool IsCurrent => IsRunning && AppPaths.Read(AppPaths.State).Get("watcher") == Stamp;

        /// <summary>A configuração mudou: relê e varre.</summary>
        public static void Wake()
        {
            if (EventWaitHandle.TryOpenExisting(WakeName, out var e)) using (e) e.Set();
        }

        /// <summary>Encerra o monitor e espera, por no máximo 10 s. Devolve se ele parou.</summary>
        public static bool Stop()
        {
            for (var clock = Stopwatch.StartNew(); IsRunning && clock.Elapsed.TotalSeconds < 10; Thread.Sleep(100))
                if (EventWaitHandle.TryOpenExisting(StopName, out var e)) using (e) e.Set();
            return !IsRunning;
        }

        /// <summary>Liga (ou avisa que a configuração mudou) ou desliga o monitoramento, agora e nos próximos logons.</summary>
        public static void Apply(bool on)
        {
            if (!on)
            {
                Scheduler.Disable();
                Stop();
                return;
            }
            if (IsCurrent) Wake();
            else { Stop(); Program.StartWorker("--watch"); }
            Scheduler.Enable();
        }

        /// <summary>Ao abrir o programa: troca um monitor de outra versão, corrige o agendamento e religa o que estiver parado.</summary>
        public static void Ensure()
        {
            // Configurações antigas não diziam se a cópia era automática; quem sabe é o Agendador.
            if (AppPaths.Read(AppPaths.Config).Get("automatic") == null && File.Exists(AppPaths.Config))
            {
                var old = Config.Load();
                old.Automatic = Scheduler.IsEnabled;
                old.Save();
            }
            Scheduler.Repair();
            var config = Config.Load();
            if (!config.IsComplete || !config.Automatic || IsCurrent) return;
            Stop();
            Program.StartWorker("--watch");
        }

        public static int Run()
        {
            using (new Mutex(false, Name, out bool created))
            {
                if (!created) return BackupRunner.Busy;
                using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName))
                using (var wake = new EventWaitHandle(false, EventResetMode.AutoReset, WakeName))
                using (var cts = new CancellationTokenSource())
                {
                    var wait = ThreadPool.RegisterWaitForSingleObject(stop, (s, t) => cts.Cancel(), null, -1, true);
                    try
                    {
                        FileSystem.TryDelete(AppPaths.Progress(Job.Scan));
                        AppPaths.UpdateState(s => s.Set("watcher", Stamp));
                        StorePackage.RestartAfterUpdate("--watch" + (AppPaths.IsDefault ? "" : " --data \"" + AppPaths.DataDir + "\""));
                        Log.Write(L.T("Monitoramento iniciado.", "Monitoring started."));
                        using (var w = new Watcher(cts.Token)) w.Loop(stop, wake);
                        Log.Write(L.T("Monitoramento encerrado.", "Monitoring stopped."));
                        return BackupRunner.Ok;
                    }
                    finally { wait.Unregister(null); }
                }
            }
        }

        private readonly CancellationToken cancel;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly AutoResetEvent signal = new AutoResetEvent(false);
        private readonly Keeper keeper = new Keeper();
        private readonly object gate = new object();
        private readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Saved> saves = new Dictionary<string, Saved>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<FileSystemWatcher> broken = new HashSet<FileSystemWatcher>();
        private volatile string[] ignored = new string[0];
        private Config config;
        private bool overflow;
        private long scanAt, syncAt, openAt, blockedUntil, lastWork;
        private Task<string> reach;

        private Watcher(CancellationToken cancel) { this.cancel = cancel; }

        private long Now => clock.ElapsedMilliseconds;

        private void Loop(WaitHandle stop, WaitHandle wake)
        {
            var handles = new[] { stop, wake, signal };
            bool reload = true;
            while (!cancel.IsCancellationRequested)
            {
                try
                {
                    if (reload)
                    {
                        config = Config.Load();
                        if (!config.IsComplete || !config.Automatic) return;
                        ignored = config.OwnFolders().ToArray();
                        foreach (var gone in watchers.Keys.Where(k => !config.Sources.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList()) Close(gone);
                        scanAt = openAt = blockedUntil = 0;
                        syncAt = config.HasPair ? 0 : Never;
                        reload = false;
                    }
                    OpenWatchers();
                    if (Now >= blockedUntil)
                    {
                        if (Now >= scanAt) Scan(); else Save();
                    }
                    if (Now >= syncAt) Sync();
                    if (keeper.IsOpen && Now - lastWork >= 2 * Minute)
                    {
                        keeper.Close();
                        FileSystem.TrimMemory();
                    }
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    // Nem o arquivo de estado pôde ser gravado (disco cheio, por exemplo). Continua tentando.
                    Log.Write(L.T("Falha no monitoramento: ", "Monitoring failed: ") + e.Message);
                    blockedUntil = Now + Minute;
                    if (syncAt <= Now) syncAt = Now + Minute;
                }
                if (WaitHandle.WaitAny(handles, NextWait()) == 1) reload = true;
            }
        }

        private int NextWait()
        {
            long next = scanAt;
            lock (gate)
            {
                foreach (var p in pending) next = Math.Min(next, ReadyAt(p.Key, p.Value));
                if (overflow) next = 0;
            }
            next = Math.Max(next, blockedUntil);
            if (reach == null) next = Math.Min(next, syncAt);
            if (watchers.Count < config.Sources.Count) next = Math.Min(next, openAt);
            if (keeper.IsOpen) next = Math.Min(next, lastWork + 2 * Minute);
            return (int)Math.Max(0, Math.Min(next - Now + 1, 60 * Minute));
        }

        // ---------------------------------------------------------------- avisos do Windows

        private void OpenWatchers()
        {
            List<FileSystemWatcher> failed;
            lock (gate) { failed = broken.ToList(); broken.Clear(); }
            foreach (var key in watchers.Where(w => failed.Contains(w.Value)).Select(w => w.Key).ToList())
            {
                Close(key);
                openAt = 0;
            }
            if (watchers.Count >= config.Sources.Count || Now < openAt) return;
            foreach (var source in config.Sources.Where(s => !watchers.ContainsKey(s)))
            {
                FileSystemWatcher w = null;
                try
                {
                    w = new FileSystemWatcher(source)
                    {
                        IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                    };
                    w.Changed += (s, e) => Add(e.FullPath, false);
                    w.Created += (s, e) => Add(e.FullPath, true);
                    w.Deleted += (s, e) => Add(e.FullPath, true);
                    w.Renamed += (s, e) => { Add(e.OldFullPath, true); Add(e.FullPath, true); };
                    w.Error += (s, e) => { lock (gate) { overflow = true; broken.Add((FileSystemWatcher)s); } signal.Set(); };
                    w.EnableRaisingEvents = true;
                    watchers[source] = w;
                    scanAt = 0; // algo pode ter mudado enquanto ninguém olhava
                }
                catch (Exception e) when (e is ArgumentException || e is IOException || e is UnauthorizedAccessException)
                {
                    w?.Dispose(); // pasta ausente no momento (unidade desconectada): tenta de novo
                }
            }
            openAt = Now + Minute;
        }

        private void Close(string source)
        {
            watchers[source].Dispose();
            watchers.Remove(source);
        }

        private void Add(string path, bool structural)
        {
            foreach (var folder in ignored) if (Config.IsInside(path, folder)) return;
            lock (gate)
            {
                if (pending.TryGetValue(path, out var p))
                {
                    p.Last = Now;
                    p.Structural |= structural;
                    return;
                }
                if (overflow) return;
                if (pending.Count >= MaxPending) { pending.Clear(); overflow = true; }
                else pending[path] = new Pending { First = Now, Last = Now, Structural = structural };
            }
            signal.Set();
        }

        // ---------------------------------------------------------------- gravação

        private long ReadyAt(string path, Pending p)
        {
            long at = Math.Max(p.NotBefore, Math.Min(p.Last + Quiet, p.First + Longest));
            if (!saves.TryGetValue(path, out var s)) return at;
            while (s.Times.Count > 0 && s.Times.Peek() < Now - 60 * Minute) s.Times.Dequeue();
            long interval = s.Size >= LargeFile ? LargeInterval : s.Times.Count >= BusyVersions ? BusyInterval : 0;
            if (s.Last + interval <= at) return at;
            return File.Exists(FileSystem.Long(path)) ? s.Last + interval : at; // uma exclusão não espera
        }

        private Dictionary<string, Pending> TakeReady()
        {
            lock (gate)
            {
                var ready = pending.Where(p => ReadyAt(p.Key, p.Value) <= Now).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
                foreach (var key in ready.Keys) pending.Remove(key);
                return ready;
            }
        }

        private void PutBack(string path, Pending p)
        {
            lock (gate)
            {
                if (!pending.TryGetValue(path, out var newer)) { pending[path] = p; return; }
                newer.First = p.First;
                newer.Structural |= p.Structural;
                newer.Attempts = p.Attempts;
                newer.NotBefore = p.NotBefore;
            }
        }

        private void Save()
        {
            bool full;
            lock (gate) full = overflow;
            if (full) { Scan(); return; }
            var ready = TakeReady();
            if (ready.Count == 0) return;
            int result = keeper.Save(ready.ToDictionary(p => p.Key, p => p.Value.Structural, StringComparer.OrdinalIgnoreCase), (path, size) =>
            {
                if (!saves.TryGetValue(path, out var s)) saves[path] = s = new Saved();
                s.Last = Now;
                s.Size = size;
                s.Times.Enqueue(Now);
            }, cancel, out var retry);
            lastWork = Now;
            foreach (var path in retry)
            {
                // Uma pasta pode ter sido lida só em parte; o que faltou volta como um caminho próprio.
                if (!ready.TryGetValue(path, out var p)) p = new Pending { First = Now, Last = Now };
                if (result == BackupRunner.Ok)
                {
                    if (++p.Attempts > 12) continue; // fica para a varredura
                    p.NotBefore = Now + Math.Min(5 * Minute, 2 * Second << p.Attempts);
                }
                PutBack(path, p);
            }
            Finish(result);
            if (result != BackupRunner.Ok) return;
            if (keeper.Switched) scanAt = 0;
            if (keeper.Changed && config.HasPair) syncAt = Math.Min(syncAt, Now + SyncDelay);
        }

        private void Scan()
        {
            lock (gate)
            {
                // A varredura cobre o que ficou sem aviso. O que está na fila continua nela: pode ser um arquivo em uso agora.
                if (overflow) pending.Clear();
                overflow = false;
            }
            int result;
            FileSystem.EnterBackgroundMode();
            try { result = keeper.Scan(cancel); }
            finally { FileSystem.LeaveBackgroundMode(); }
            lastWork = Now;
            scanAt = result == BackupRunner.Ok ? Now + 60 * Minute : 0;
            if (result == BackupRunner.Ok && config.HasPair) syncAt = Math.Min(syncAt, Now);
            foreach (var old in saves.Where(s => s.Value.Last < Now - 60 * Minute).Select(s => s.Key).ToList()) saves.Remove(old);
            Finish(result);
        }

        private void Finish(int result)
        {
            blockedUntil = result == BackupRunner.Failed ? Now + 5 * Minute
                : result == BackupRunner.Busy ? Now + (keeper.Offline ? Minute : 2 * Second) : 0;
            var state = AppPaths.Read(AppPaths.State);
            if (result == BackupRunner.Failed)
            {
                if ((DateTime.UtcNow - BackupRunner.ParseTime(state.Get("lastsuccess"))).TotalHours >= 24)
                    Program.Notify(L.T("Seus arquivos não estão sendo copiados", "Your files are not being backed up"), state.Get("error"));
            }
            else if (state.SpaceWarning() is string warning) Program.Notify(L.T("Pouco espaço para o histórico", "Little space for the history"), warning);
        }

        // ---------------------------------------------------------------- segundo destino

        /// <summary>Confere em paralelo se os dois destinos respondem (uma rede desligada demora) e só então inicia a sincronização.</summary>
        private void Sync()
        {
            if (reach == null)
            {
                var destinations = config.Destinations;
                reach = Task.Run(() => destinations.FirstOrDefault(d => !BackupRunner.IsAvailable(d)));
                reach.ContinueWith(t => signal.Set());
                return;
            }
            if (!reach.IsCompleted) return;
            string away = reach.IsFaulted ? config.Network : reach.Result;
            reach = null;
            syncAt = Now + 2 * Minute;
            if (away != null) { Synchronizer.Away(away); return; }
            if (BackupRunner.IsRunning(Job.Sync)) return;
            Program.StartWorker("--sync --auto");
            syncAt = Never;
        }

        public void Dispose()
        {
            foreach (var w in watchers.Values) w.Dispose();
            keeper.Dispose();
        }
    }
}
