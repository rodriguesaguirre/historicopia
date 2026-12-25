using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace Instante.Core
{
    /// <summary>
    /// O Agendador de Tarefas inicia o monitor no logon e, de hora em hora, o reinicia se ele tiver parado.
    /// Não precisa de administrador. Na versão da Store, quem inicia o monitor é o próprio Windows (StorePackage).
    /// </summary>
    internal static class Scheduler
    {
        public static string TaskName =>
            AppPaths.IsDefault ? AppPaths.FileName + " Backup " + Environment.UserName : AppPaths.InstanceName("task");

        /// <summary>Tarefas criadas quando o programa tinha outro nome.</summary>
        private static string[] FormerTasks =>
            AppPaths.IsDefault ? AppPaths.FormerNames.Select(n => n + " Backup " + Environment.UserName).ToArray() : new string[0];

        private static string Arguments =>
            "--watch" + (AppPaths.IsDefault ? "" : " --data \"" + AppPaths.DataDir + "\"");

        public static bool IsEnabled => StorePackage.IsPackaged ? StorePackage.IsStartupOn : Exists(TaskName) || FormerTasks.Any(Exists);

        private static bool Exists(string task) => RunTool("/Query /TN \"" + task + "\"", out _) == 0;

        /// <summary>Corrige a tarefa se o programa tiver mudado de pasta ou de nome.</summary>
        public static void Repair()
        {
            if (StorePackage.IsPackaged)
            {
                var config = Config.Load();
                if (config.IsComplete && config.Automatic) Enable();
                return;
            }
            foreach (var task in FormerTasks) Adopt(task);
            if (RunTool("/Query /XML /TN \"" + TaskName + "\"", out string xml) != 0) return;
            if (xml.IndexOf("<Command>" + SecurityElement.Escape(ExePath) + "</Command>", StringComparison.OrdinalIgnoreCase) < 0 ||
                xml.IndexOf("<Arguments>--watch", StringComparison.Ordinal) < 0) Enable();
        }

        private static string ExePath => typeof(Scheduler).Assembly.Location;

        public static void Enable()
        {
            if (StorePackage.IsPackaged)
            {
                if (!AppPaths.IsDefault) return; // o pacote só tem uma inicialização, a da pasta de dados normal
                bool on = StorePackage.EnableStartup();
                AppPaths.UpdateState(s => s.Set("startupblocked", on ? 0 : 1));
                return;
            }
            string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().User.Value);
            var now = DateTime.Now;
            string start = now.Date.AddHours(now.Hour).ToString("yyyy-MM-dd'T'HH:mm:ss");
            string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Description>Guarda o histórico das alterações nas pastas escolhidas.</Description></RegistrationInfo>
  <Triggers>
    <LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger>
    <TimeTrigger>
      <Repetition><Interval>PT1H</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
      <StartBoundary>{start}</StartBoundary>
      <Enabled>true</Enabled>
    </TimeTrigger>
  </Triggers>
  <Principals><Principal id=""Author""><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author""><Exec><Command>{SecurityElement.Escape(ExePath)}</Command><Arguments>{SecurityElement.Escape(Arguments)}</Arguments></Exec></Actions>
</Task>";
            string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(file, xml, Encoding.Unicode);
                if (RunTool("/Create /F /TN \"" + TaskName + "\" /XML \"" + file + "\"", out string output) != 0)
                    throw new IOException(L.T("O Windows não aceitou o agendamento: ", "Windows did not accept the scheduled task: ") + output.Trim());
            }
            finally { FileSystem.TryDelete(file); }
        }

        /// <summary>Substitui uma tarefa antiga pela atual. A antiga só sai depois que a nova existe.</summary>
        internal static void Adopt(string task)
        {
            if (!Exists(task)) return;
            Enable();
            Delete(task);
        }

        public static void Disable()
        {
            if (!StorePackage.IsPackaged) RemoveTasks();
            else if (AppPaths.IsDefault) StorePackage.DisableStartup();
        }

        /// <summary>As tarefas da pasta de dados atual; em um pacote, as deixadas pela versão avulsa.</summary>
        public static void RemoveTasks()
        {
            foreach (var task in FormerTasks.Concat(new[] { TaskName })) Delete(task);
        }

        private static void Delete(string task)
        {
            if (Exists(task) && RunTool("/Delete /F /TN \"" + task + "\"", out string output) != 0)
                throw new IOException(L.T("Não foi possível remover o agendamento: ", "Could not remove the scheduled task: ") + output.Trim());
        }

        private static int RunTool(string arguments, out string output)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var p = Process.Start(info))
            {
                var errors = p.StandardError.ReadToEndAsync();
                output = p.StandardOutput.ReadToEnd() + errors.Result;
                p.WaitForExit();
                return p.ExitCode;
            }
        }
    }
}
