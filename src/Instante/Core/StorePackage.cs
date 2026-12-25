using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Instante.Core
{
    /// <summary>
    /// O que muda quando o programa vem da Microsoft Store (pacote MSIX): os dados ficam na pasta do pacote, removida na
    /// desinstalação, e quem inicia o monitor no logon é a inicialização do próprio Windows, não o Agendador.
    /// </summary>
    internal static class StorePackage
    {
        /// <summary>O mesmo programa com outro nome, porque a inicialização do Windows não aceita argumentos.</summary>
        public const string MonitorExe = "HistoricopiaMonitor";
        private const string TaskId = "HistoricopiaMonitor";

        /// <summary>Null fora de um pacote.</summary>
        public static readonly string FamilyName = ReadFamilyName();
        public static bool IsPackaged => FamilyName != null;

        private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        public static string Folder(string name) => Path.Combine(LocalAppData, "Packages", FamilyName, name);

        private static string ReadFamilyName()
        {
            int length = 0;
            if (GetCurrentPackageFamilyName(ref length, null) != 122) return null; // 122: há um nome, falta o espaço para ele
            var name = new StringBuilder(length);
            return GetCurrentPackageFamilyName(ref length, name) == 0 ? name.ToString() : null;
        }

        /// <summary>
        /// Dentro de AppData, o Windows desvia o que um pacote cria para uma área só dele: os outros programas não veriam o
        /// arquivo, e ele sumiria na desinstalação.
        /// </summary>
        public static bool IsRedirected(string path)
        {
            string root = Path.GetDirectoryName(LocalAppData);
            return Config.IsInside(path, root) && !(IsPackaged && Config.IsInside(path, Path.Combine(LocalAppData, "Packages", FamilyName)));
        }

        public static void CheckWritable(string path)
        {
            if (IsPackaged && IsRedirected(path))
                throw new UnauthorizedAccessException(L.T("A versão da Microsoft Store não pode gravar dentro da pasta AppData. Escolha outra pasta.", "The Microsoft Store version cannot write inside the AppData folder. Choose another folder."));
        }

        /// <summary>Pede ao Windows para abrir este processo de novo se ele cair ou for fechado por uma atualização da Store.</summary>
        public static void RestartAfterUpdate(string arguments)
        {
            if (IsPackaged) RegisterApplicationRestart(arguments, 0);
        }

        // ---------------------------------------------------------------- início com o Windows

        /// <summary>Liga o início automático. False se o usuário ou a empresa o desativou nas Configurações do Windows: só lá se reativa.</summary>
        public static bool EnableStartup()
        {
            try
            {
                object task = StartupTask();
                if (IsOn(task)) return true;
                Call(task.GetType(), "RequestEnableAsync", task);
                return IsOn(StartupTask());
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                // O monitoramento funciona sem isto: a janela avisa, em vez de parar.
                Log.Write(L.T("Falha ao ligar o início automático: ", "Could not turn on automatic startup: ") + (e.InnerException ?? e).Message);
                return false;
            }
        }

        public static void DisableStartup()
        {
            try
            {
                object task = StartupTask();
                if (State(task) == "Enabled") task.GetType().GetMethod("Disable").Invoke(task, null);
            }
            catch (Exception e) when (!(e is OutOfMemoryException)) { throw new IOException(L.T("O Windows não desligou o início automático: ", "Windows did not turn off automatic startup: ") + (e.InnerException ?? e).Message, e); }
        }

        public static bool IsStartupOn => IsOn(StartupTask());

        private static string State(object task) => task.GetType().GetProperty("State").GetValue(task).ToString();
        private static bool IsOn(object task) => State(task).StartsWith("Enabled", StringComparison.Ordinal);

        // O .NET Framework conhece as APIs do Windows sem biblioteca adicional, mas só por reflexão.
        private static Type WindowsType(string name, string library) => Type.GetType(name + ", " + library + ", ContentType=WindowsRuntime", true);

        private static object StartupTask()
        {
            var type = WindowsType("Windows.ApplicationModel.StartupTask", "Windows.ApplicationModel");
            return Call(type, "GetAsync", null, TaskId);
        }

        /// <summary>Chama um método assíncrono do Windows e espera o resultado.</summary>
        private static object Call(Type type, string name, object target, params object[] arguments)
        {
            var method = type.GetMethod(name);
            object operation = method.Invoke(target, arguments);
            var info = WindowsType("Windows.Foundation.IAsyncInfo", "Windows.Foundation");
            var status = info.GetProperty("Status");
            for (int i = 0; status.GetValue(operation).ToString() == "Started"; i++)
            {
                if (i > 500) throw new IOException(L.T("O Windows não respondeu ao pedido de início automático.", "Windows did not respond to the automatic startup request."));
                Thread.Sleep(20);
            }
            if (status.GetValue(operation).ToString() != "Completed")
                throw new IOException(L.T("O Windows recusou o início automático.", "Windows refused automatic startup."), (Exception)info.GetProperty("ErrorCode").GetValue(operation));
            return method.ReturnType.GetMethod("GetResults").Invoke(operation, null); // o objeto em si não informa as interfaces dele
        }

        // ---------------------------------------------------------------- vindo da versão fora da Store

        public static string FormerDataDir => Path.Combine(LocalAppData, AppPaths.InternalId);

        /// <summary>Há configurações da versão avulsa e nenhuma aqui?</summary>
        public static bool CanImport => IsPackaged && AppPaths.IsDefault && !File.Exists(AppPaths.Config) && File.Exists(Path.Combine(FormerDataDir, "config.txt"));

        /// <summary>
        /// Continua daqui o que a versão avulsa fazia, com a mesma configuração e o mesmo histórico. Ela é parada e fica com
        /// o monitoramento desligado, para as duas não gravarem no mesmo backup.
        /// </summary>
        public static void Import(string from, Action removeTasks)
        {
            string here = AppPaths.DataDir;
            AppPaths.DataDir = from; // as travas da outra versão dependem da pasta de dados dela
            try
            {
                if (!Watcher.Stop()) throw new IOException(L.T("A versão anterior não parou de monitorar. Tente de novo em instantes.", "The previous version did not stop monitoring. Try again in a moment."));
                foreach (Job job in Enum.GetValues(typeof(Job)))
                {
                    BackupRunner.Stop(job);
                    if (BackupRunner.IsRunning(job)) throw new IOException(L.T("A versão anterior ainda está trabalhando. Tente de novo em instantes.", "The previous version is still working. Try again in a moment."));
                }
            }
            finally { AppPaths.DataDir = here; }
            removeTasks();

            Directory.CreateDirectory(here);
            string state = Path.Combine(from, "state.txt"), config = Path.Combine(from, "config.txt");
            string notice = AppPaths.Read(AppPaths.State).Get("notice"); // já aceito aqui
            if (File.Exists(state)) File.Copy(state, AppPaths.State, true);
            if (notice != null) AppPaths.UpdateState(s => s.Set("notice", notice));
            // Regravado no lugar: um arquivo novo ali seria desviado, e a versão avulsa não o veria.
            string text = File.ReadAllText(config);
            var off = KeyValues.Parse(text);
            off.Set("automatic", 0);
            using (var fs = new FileStream(config, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                var bytes = Encoding.UTF8.GetBytes(off.ToString());
                fs.Write(bytes, 0, bytes.Length);
                fs.SetLength(bytes.Length);
            }
            FileSystem.WriteAtomic(AppPaths.Config, Encoding.UTF8.GetBytes(text));
            Log.Write(L.T("Configurações trazidas da versão instalada fora da Store.", "Settings brought from the version installed outside the Store."));
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetCurrentPackageFamilyName(ref int length, StringBuilder name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterApplicationRestart(string arguments, int flags);
    }
}
