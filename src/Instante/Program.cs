using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Instante.Core;
using Instante.UI;

namespace Instante
{
    /// <summary>
    /// Sem argumentos abre a janela. --watch monitora as pastas em segundo plano, --stop encerra o monitor, --scan faz uma única
    /// varredura, --sync iguala os dois destinos, --verify confere os dados, --auto usa prioridade baixa e --data troca a pasta de configuração.
    /// "--backup --auto" é como as versões anteriores agendavam a cópia de hora em hora.
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            int data = Array.IndexOf(args, "--data");
            if (data >= 0 && data + 1 < args.Length) AppPaths.DataDir = args[data + 1];
            FileSystem.ExposeCloudPlaceholders();

            bool auto = args.Contains("--auto");
            // Iniciado pelo Windows no logon, sem argumentos (versão da Store).
            if (args.Length == 0 && Path.GetFileNameWithoutExtension(Application.ExecutablePath).Equals(StorePackage.MonitorExe, StringComparison.OrdinalIgnoreCase)) args = new[] { "--watch" };
            if (args.Contains("--stop")) { Watcher.Stop(); return 0; }
            if (args.Contains("--watch") || (args.Contains("--backup") && auto)) return OnLargeStack(Watcher.Run);
            if (args.Contains("--scan") || args.Contains("--backup")) return RunWorker(Job.Scan, auto);
            if (args.Contains("--sync")) return RunWorker(Job.Sync, auto);
            if (args.Contains("--verify")) return RunWorker(Job.Verify, auto);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Theme.Initialize();
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + AppPaths.InstanceName("show"), out bool first))
            {
                if (!first) { show.Set(); return 0; }
                Application.Run(new MainForm(show));
            }
            return 0;
        }

        /// <summary>Pilha folgada para pastas muito aninhadas.</summary>
        private static int OnLargeStack(Func<int> work)
        {
            int result = BackupRunner.Failed;
            var thread = new Thread(() => result = work(), 16 * 1024 * 1024);
            thread.Start();
            thread.Join();
            return result;
        }

        private static int RunWorker(Job job, bool auto)
        {
            int result = OnLargeStack(() =>
            {
                if (auto) FileSystem.EnterBackgroundMode();
                return BackupRunner.Run(job);
            });
            if (job == Job.Scan && result == BackupRunner.Ok && Config.Load().HasPair) StartWorker(auto ? "--sync --auto" : "--sync");
            return result;
        }

        /// <summary>Um backup que para em silêncio é inútil: avisa, mas no máximo uma vez por dia.</summary>
        public static void Notify(string title, string text)
        {
            var now = DateTime.UtcNow;
            if ((now - BackupRunner.ParseTime(AppPaths.Read(AppPaths.State).Get("lastwarned"))).TotalHours < 24) return;
            AppPaths.UpdateState(s => s.Set("lastwarned", BackupRunner.Now()));
            var thread = new Thread(() =>
            {
                using (var icon = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath), Text = AppPaths.AppName, Visible = true })
                {
                    icon.ShowBalloonTip(10000, title, text, ToolTipIcon.Warning);
                    var clock = Stopwatch.StartNew();
                    while (clock.Elapsed.TotalSeconds < 10) { Application.DoEvents(); Thread.Sleep(50); }
                }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        /// <summary>Inicia o monitor ou uma tarefa em outro processo.</summary>
        public static void StartWorker(string mode)
        {
            string args = mode + (AppPaths.IsDefault ? "" : " --data \"" + AppPaths.DataDir + "\"");
            using (Process.Start(new ProcessStartInfo(Application.ExecutablePath, args) { UseShellExecute = false })) { }
        }
    }
}
