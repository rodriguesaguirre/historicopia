using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Instante.Core
{
    /// <summary>Onde ficam configuração, estado, registro e cache.</summary>
    internal static class AppPaths
    {
        public const string AppName = "Historicópia";

        /// <summary>Nome da pasta criada nos destinos e do agendamento, sem acento. Ao mudar, o anterior vai para FormerNames.</summary>
        public const string FileName = "Historicopia";
        public static readonly string[] FormerNames = { "Instante" };

        /// <summary>Separa os backups de cada computador e usuário no mesmo destino.</summary>
        public static string Computer => Environment.MachineName + "-" + Environment.UserName;

        /// <summary>Identificador interno (pasta de dados e travas). Nunca muda, para uma troca de nome não perder as configurações.</summary>
        internal const string InternalId = "Instante";

        public static string DefaultDataDir => StorePackage.IsPackaged ? StorePackage.Folder("LocalState") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), InternalId);

        private static string dataDir = DefaultDataDir;
        public static string DataDir
        {
            get => dataDir;
            set => dataDir = Path.GetFullPath(value).TrimEnd('\\');
        }
        public static bool IsDefault => string.Equals(dataDir, DefaultDataDir, StringComparison.OrdinalIgnoreCase);

        /// <summary>Cópias para abrir em outros programas, que não enxergam a pasta temporária desviada de um pacote.</summary>
        public static string Temp => StorePackage.IsPackaged ? StorePackage.Folder("TempState") : Path.GetTempPath();

        public static string Config => Path.Combine(DataDir, "config.txt");
        public static string State => Path.Combine(DataDir, "state.txt");
        public static string Progress(Job job) => Path.Combine(DataDir, "progress-" + job.ToString().ToLowerInvariant() + ".txt");
        public static string Log => Path.Combine(DataDir, "log.txt");
        public static string Cache => Path.Combine(DataDir, "cache");

        /// <summary>Nome estável e único por pasta de dados, usado em travas e na tarefa agendada.</summary>
        public static string InstanceName(string suffix)
        {
            var b = Encoding.UTF8.GetBytes(DataDir.ToUpperInvariant());
            return InternalId + "-" + Hash256.Compute(b, 0, b.Length).ToString().Substring(0, 12) + "-" + suffix;
        }

        public static KeyValues Read(string path)
        {
            // Outro processo pode estar trocando o arquivo neste instante.
            for (int i = 0; ; i++)
            {
                try { return KeyValues.Parse(File.ReadAllText(path, Encoding.UTF8)); }
                catch (FileNotFoundException) { return new KeyValues(); }
                catch (DirectoryNotFoundException) { return new KeyValues(); }
                catch (IOException) when (i < 5) { System.Threading.Thread.Sleep(20); }
                catch (UnauthorizedAccessException) when (i < 5) { System.Threading.Thread.Sleep(20); }
            }
        }

        /// <summary>Altera o estado sem perder o que outro processo gravou ao mesmo tempo.</summary>
        public static void UpdateState(Action<KeyValues> change)
        {
            using (var m = new System.Threading.Mutex(false, @"Local\" + InstanceName("state")))
            {
                try { m.WaitOne(); }
                catch (System.Threading.AbandonedMutexException) { }
                try
                {
                    var kv = Read(State);
                    change(kv);
                    Write(State, kv);
                }
                finally { m.ReleaseMutex(); }
            }
        }

        public static void Write(string path, KeyValues kv)
        {
            Directory.CreateDirectory(DataDir);
            for (int i = 0; ; i++)
            {
                try { FileSystem.WriteAtomic(path, Encoding.UTF8.GetBytes(kv.ToString())); return; }
                catch (IOException) when (i < 10) { System.Threading.Thread.Sleep(20); }
            }
        }
    }

    internal sealed class Config
    {
        public List<string> Sources = new List<string>();
        public List<string> Exclusions = new List<string> { "*.tmp", "~$*", "Thumbs.db", "*.crdownload", "*.partial" };
        /// <summary>Destinos em ordem de preferência: a cópia é feita no primeiro disponível e depois sincronizada com o outro.</summary>
        public string Local = "", Network = "";
        public RetentionPolicy Retention = new RetentionPolicy();
        /// <summary>Limite de espaço em cada destino, em GB. Zero = sem limite.</summary>
        public long LocalLimit, NetworkLimit;
        /// <summary>Monitorar em segundo plano e iniciar com o Windows.</summary>
        public bool Automatic = true;

        public long LimitFor(string destination) => destination == Network ? NetworkLimit : LocalLimit;

        public List<string> Destinations => new[] { Local, Network }.Where(d => d.Length > 0).ToList();
        public bool HasPair => Local.Length > 0 && Network.Length > 0;
        public bool IsComplete => Sources.Count > 0 && Destinations.Count > 0;

        /// <summary>Pasta real do backup: separa computadores e usuários que dividem o mesmo destino. Acessa o destino, que pode demorar.</summary>
        public static string ResolveRepository(string destination) =>
            RepositoryCandidates(destination).FirstOrDefault(Repository.Exists) ?? DefaultRepositories(destination).First();

        /// <summary>Onde o backup pode estar em um destino: na própria pasta escolhida ou na subpasta com o nome atual ou antigo do programa.</summary>
        public static IEnumerable<string> RepositoryCandidates(string destination) =>
            new[] { destination }.Concat(DefaultRepositories(destination));

        private static IEnumerable<string> DefaultRepositories(string destination) =>
            new[] { AppPaths.FileName }.Concat(AppPaths.FormerNames).Select(n => Path.Combine(destination, n, AppPaths.Computer));

        /// <summary>Pastas do próprio programa, que nunca entram na cópia. Não toca a rede, que pode estar fora do ar.</summary>
        public IEnumerable<string> OwnFolders()
        {
            yield return AppPaths.DataDir;
            foreach (var d in Destinations)
            {
                foreach (var r in DefaultRepositories(d)) yield return r;
                if (!FileSystem.IsNetworkPath(d) && Repository.Exists(d)) yield return d;
            }
        }

        public static Config Load()
        {
            var kv = AppPaths.Read(AppPaths.Config);
            var c = new Config();
            string single = kv.Get("destination"); // versões anteriores tinham um destino só
            if (single == null && kv.Get("local") == null) return c;
            if (single == null) { c.Local = kv.Get("local"); c.Network = kv.Get("network") ?? ""; }
            else if (FileSystem.IsNetworkPath(single)) c.Network = single;
            else c.Local = single;
            c.Sources = kv.GetAll("source").ToList();
            c.Exclusions = kv.GetAll("exclude").ToList();
            c.Retention.Months = (int)kv.GetLong("months", 6);
            c.LocalLimit = kv.GetLong("locallimit");
            c.NetworkLimit = kv.GetLong("networklimit");
            c.Automatic = kv.GetLong("automatic", 1) == 1;
            return c;
        }

        public void Save()
        {
            var kv = new KeyValues();
            kv.Set("local", Local);
            kv.Set("network", Network);
            foreach (var s in Sources) kv.Add("source", s);
            foreach (var e in Exclusions) kv.Add("exclude", e);
            kv.Set("months", Retention.Months);
            kv.Set("locallimit", LocalLimit); kv.Set("networklimit", NetworkLimit);
            kv.Set("automatic", Automatic ? 1 : 0);
            AppPaths.Write(AppPaths.Config, kv);
        }

        /// <summary>Caminho absoluto, sem barra final (exceto na raiz de uma unidade).</summary>
        public static string NormalizeFolder(string path)
        {
            path = Path.GetFullPath(path.Trim());
            return path.Length > 3 ? path.TrimEnd('\\') : path;
        }

        public static bool IsInside(string path, string folder)
        {
            string prefix = folder.TrimEnd('\\') + "\\";
            return (path.TrimEnd('\\') + "\\").StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static class Log
    {
        private static readonly object Gate = new object();

        public static void Write(string message)
        {
            lock (Gate)
            {
                try
                {
                    Directory.CreateDirectory(AppPaths.DataDir);
                    var info = new FileInfo(AppPaths.Log);
                    if (info.Exists && info.Length > 1024 * 1024) FileSystem.MoveReplace(AppPaths.Log, AppPaths.Log + ".old");
                    File.AppendAllText(AppPaths.Log, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + "\r\n", Encoding.UTF8);
                }
                catch (IOException) { } // o registro nunca pode derrubar um backup
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
