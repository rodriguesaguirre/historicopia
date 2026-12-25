using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Instante.Core;

namespace Instante.UI
{
    internal sealed class SettingsForm : DialogBase
    {
        private const int Wide = 496;

        private readonly ListBox sources = new ListBox { Size = new Size(Wide - 112, 104), IntegralHeight = false, SelectionMode = SelectionMode.MultiExtended, HorizontalScrollbar = true, Margin = new Padding(0, 0, 8, 0) };
        private readonly TextBox local = new TextBox { Width = Wide - 112, Margin = new Padding(0, 3, 8, 0) }, network = new TextBox { Width = Wide - 112, Margin = new Padding(0, 3, 8, 0) };
        private readonly Label hint = new Label { AutoSize = true, MaximumSize = new Size(Wide, 0), Margin = new Padding(0, 4, 0, 0) };
        private static readonly int[] Periods = { 1, 3, 6, 12, 24, 0 };
        private readonly ComboBox period = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160, FlatStyle = FlatStyle.System, Margin = new Padding(0, 0, 14, 0) };
        private readonly NumericUpDown localLimit = Number(), networkLimit = Number();
        private readonly TextBox exclusions = new TextBox { Width = Wide, Margin = new Padding(0) };
        private readonly CheckBox automatic = new CheckBox { Text = L.T("&Monitorar as pastas em segundo plano (inicia com o Windows)", "&Monitor the folders in the background (starts with Windows)"), AutoSize = true, Margin = new Padding(0, 14, 0, 0) };
        private bool busy;

        /// <summary>Com o resultado Retry: o usuário preferiu recuperar um backup que já existe, se possível o desta pasta.</summary>
        public string RecoverFrom { get; private set; }

        public SettingsForm(Config config, bool firstRun) : base(L.T("Configurações", "Settings"))
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            foreach (var s in firstRun ? SuggestedFolders() : config.Sources) sources.Items.Add(s);
            local.Text = config.Local;
            network.Text = config.Network;
            period.Items.AddRange(new object[] { L.T("1 mês", "1 month"), L.T("3 meses", "3 months"), L.T("6 meses", "6 months"), L.T("1 ano", "1 year"), L.T("2 anos", "2 years"), L.T("Sempre", "Forever") });
            int known = Array.IndexOf(Periods, config.Retention.Months);
            period.SelectedIndex = known >= 0 ? known : Periods.Length - 1;
            localLimit.Value = Clamp(config.LocalLimit);
            networkLimit.Value = Clamp(config.NetworkLimit);
            exclusions.Text = string.Join("; ", config.Exclusions);
            automatic.Checked = config.Automatic || firstRun;

            var folderButtons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            var add = MakeButton(L.T("A&dicionar…", "A&dd…"), (s, e) => AddFolders());
            var remove = MakeButton(L.T("&Remover", "&Remove"), (s, e) => { foreach (var x in sources.SelectedItems.Cast<object>().ToList()) sources.Items.Remove(x); });
            var browseLocal = MakeButton(L.T("&Procurar…", "&Browse…"), (s, e) => Browse(local));
            var browseNetwork = MakeButton(L.T("Pro&curar…", "Bro&wse…"), (s, e) => Browse(network));
            foreach (var b in new[] { add, remove, browseLocal, browseNetwork }) { b.AutoSize = false; b.Size = new Size(104, 28); b.Margin = new Padding(0, 0, 0, 6); }
            folderButtons.Controls.AddRange(new Control[] { add, remove });

            var retention = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, RowCount = 2, Margin = new Padding(0, 12, 0, 0) };
            string[] names = { L.T("Preservar o &histórico por", "Keep &history for"), L.T("&Limite na pasta local (GB)", "&Limit in the local folder (GB)"), L.T("L&imite na rede (GB)", "L&imit on the network (GB)") };
            var boxes = new Control[] { period, localLimit, networkLimit };
            for (int i = 0; i < boxes.Length; i++)
            {
                retention.Controls.Add(new Label { Text = names[i], AutoSize = true, Margin = new Padding(0, 0, 14, 4) }, i, 0);
                retention.Controls.Add(boxes[i], i, 1);
            }

            var ok = MakeButton("OK", (s, e) => Accept());
            var cancel = MakeButton(L.T("Cancelar", "Cancel"), null, DialogResult.Cancel);
            cancel.Margin = new Padding(0);
            var bottom = Row(ok, cancel);
            if (firstRun)
            {
                var recover = MakeButton(L.T("Recuperar um &backup existente…", "Recover an &existing backup…"), (s, e) => { RecoverFrom = (network.Text.Trim().Length > 0 ? network : local).Text.Trim(); DialogResult = DialogResult.Retry; });
                recover.Margin = new Padding(0, 0, 60, 0);
                bottom.Controls.Add(recover);
                bottom.Controls.SetChildIndex(recover, 0);
            }
            bottom.Anchor = AnchorStyles.Right;
            bottom.Margin = new Padding(0, 18, 0, 0);

            var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Location = new Point(12, 12) };
            layout.Controls.Add(Title(L.T("Pastas monitoradas", "Monitored folders"), 0));
            layout.Controls.Add(Row(sources, folderButtons));
            layout.Controls.Add(Title(L.T("Guardar o backup nesta pasta local", "Keep the backup in this local folder"), 12));
            layout.Controls.Add(Row(local, browseLocal));
            layout.Controls.Add(Title(L.T("E também nesta pasta da rede (\\\\servidor\\pasta)", "And also in this network folder (\\\\server\\folder)"), 6));
            layout.Controls.Add(Row(network, browseNetwork));
            layout.Controls.Add(hint);
            layout.Controls.Add(retention);
            layout.Controls.Add(Note(L.T("Cada salvamento vira uma versão, e arquivos excluídos continuam recuperáveis durante esse período. Com limite de espaço (0 = sem limite), as versões mais antigas saem primeiro. A versão atual de cada arquivo nunca é apagada.", "Every save becomes a version, and deleted files can be recovered during this period. With a space limit (0 = no limit), the oldest versions are removed first. The current version of each file is never deleted.")));
            layout.Controls.Add(Title(L.T("Ignorar (separe com ponto e vírgula)", "Ignore (separate with semicolons)"), 12));
            layout.Controls.Add(exclusions);
            layout.Controls.Add(automatic);
            layout.Controls.Add(bottom);
            Controls.Add(layout);

            local.TextChanged += (s, e) => UpdateHint();
            network.TextChanged += (s, e) => UpdateHint();
            AcceptButton = ok;
            CancelButton = cancel;
            Theme.Apply(this);
            hint.ForeColor = Theme.Muted;
            UpdateHint();
        }

        private static NumericUpDown Number() => new NumericUpDown { Maximum = 99999, Width = 110, Margin = new Padding(0, 0, 14, 0) };
        private static decimal Clamp(long v) => Math.Max(0, Math.Min(99999, v));
        private static Label Title(string text, int top) => new Label { Text = text, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, top, 0, 5) };
        private static Label Note(string text) => new Label { Text = text, AutoSize = true, MaximumSize = new Size(Wide, 0), ForeColor = Theme.Muted, Margin = new Padding(0, 6, 0, 0) };

        private static IEnumerable<string> SuggestedFolders() =>
            new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures }
                .Select(Environment.GetFolderPath).Where(p => p.Length > 0 && Directory.Exists(p));

        private void AddFolders()
        {
            foreach (var p in FolderPicker.Show(this, L.T("Escolha as pastas a monitorar", "Choose the folders to monitor"), true))
            {
                string folder = Config.NormalizeFolder(p);
                var all = sources.Items.Cast<string>().ToList();
                if (all.Any(s => Config.IsInside(folder, s))) continue; // já coberta
                foreach (var inner in all.Where(s => Config.IsInside(s, folder))) sources.Items.Remove(inner);
                sources.Items.Add(folder);
            }
        }

        private void Browse(TextBox box)
        {
            var p = FolderPicker.Show(this, box == local ? L.T("Escolha a pasta local do backup", "Choose the local backup folder") : L.T("Escolha a pasta da rede", "Choose the network folder"), false, box.Text);
            if (p.Length > 0) box.Text = p[0];
        }

        private void UpdateHint()
        {
            string text = "", d = local.Text.Trim();
            try
            {
                if (d.Length > 0 && network.Text.Trim().Length > 0)
                    text = L.T("As versões são guardadas na pasta local e enviadas à rede em seguida. Com a rede fora do ar, o histórico continua na pasta local. Cada pasta guarda o backup completo.", "Versions are saved in the local folder and then sent to the network. If the network is down, the history continues in the local folder. Each folder holds the complete backup.");
                else if (d.Length > 0 && !d.StartsWith(@"\\") && sources.Items.Cast<string>().Any(s =>
                        string.Equals(Path.GetPathRoot(s), Path.GetPathRoot(d), StringComparison.OrdinalIgnoreCase)))
                    text = L.T("Esta pasta fica no mesmo disco dos seus arquivos: protege contra erros, mas não contra defeito no disco.", "This folder is on the same disk as your files: it protects against mistakes, but not against disk failure.");
            }
            catch (ArgumentException) { }
            hint.Text = text;
            hint.Visible = text.Length > 0;
        }

        private static string Folder(TextBox box)
        {
            string text = box.Text.Trim();
            if (text.Length == 0) return "";
            if (!Path.IsPathRooted(text)) throw new IOException(L.T("Informe o caminho completo do destino: ", "Enter the full path of the destination: ") + text);
            return Config.NormalizeFolder(text);
        }

        private async void Accept()
        {
            if (busy) return;
            busy = true; // a rede pode demorar a responder; enquanto isso a janela continua viva e dá para cancelar
            UseWaitCursor = true;
            try
            {
                if (sources.Items.Count == 0) throw new IOException(L.T("Adicione pelo menos uma pasta para monitorar.", "Add at least one folder to monitor."));
                string here = Folder(local), there = Folder(network);
                if (here.Length + there.Length == 0) throw new IOException(L.T("Escolha onde guardar o backup.", "Choose where to keep the backup."));
                if (here.Length > 0 && there.Length > 0 && (Config.IsInside(here, there) || Config.IsInside(there, here)))
                    throw new IOException(L.T("A pasta local e a da rede precisam ser lugares diferentes, uma fora da outra.", "The local and network folders must be different places, not one inside the other."));
                foreach (string folder in new[] { here, there }.Where(f => f.Length > 0)) StorePackage.CheckWritable(folder);
                var before = Config.Load().Destinations;
                var reachable = new List<string>();
                foreach (string folder in new[] { here, there }.Where(f => f.Length > 0))
                {
                    bool sameAsBefore = before.Contains(folder, StringComparer.OrdinalIgnoreCase);
                    bool available = await Task.Run(() => BackupRunner.IsAvailable(folder));
                    if (!available && !sameAsBefore && folder.StartsWith(@"\\"))
                    {
                        IntPtr owner = Handle;
                        await Task.Run(() => NetworkShare.Connect(owner, folder));
                        available = await Task.Run(() => BackupRunner.IsAvailable(folder));
                    }
                    if (!Visible) return; // cancelado durante a espera
                    if (!available && !sameAsBefore)
                    {
                        if (MessageBox.Show(this, L.T("A pasta não existe:\n", "The folder does not exist:\n") + folder + L.T("\n\nDeseja criá-la?", "\n\nCreate it?"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                        await Task.Run(() => Directory.CreateDirectory(folder));
                        available = true;
                        if (!Visible) return;
                    }
                    if (available) reachable.Add(folder);
                }
                // Instalação nova, mas o destino já tem backup: começar sem recuperar registraria tudo como excluído, ou deixaria o antigo esquecido.
                if (!AppPaths.Read(AppPaths.State).GetAll("repository").Any())
                {
                    string other = await Task.Run(() => reachable.FirstOrDefault(d => Recovery.Find(d).Count > 0));
                    if (!Visible) return;
                    var answer = other == null ? DialogResult.No : MessageBox.Show(this, L.T("Já existe um backup em ", "There is already a backup at ") + other + ".\n\n" +
                        L.T("Se este é um computador novo ou o Windows foi reinstalado, recupere os arquivos antes de ligar o monitoramento.\n\nRecuperar agora?", "If this is a new computer or Windows was reinstalled, recover your files before turning on monitoring.\n\nRecover now?"),
                        Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (answer == DialogResult.Cancel) return;
                    if (answer == DialogResult.Yes) { RecoverFrom = other; DialogResult = DialogResult.Retry; return; }
                }
                var c = new Config
                {
                    Sources = sources.Items.Cast<string>().ToList(),
                    Local = here,
                    Network = there,
                    Exclusions = exclusions.Text.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList(),
                    Retention = new RetentionPolicy { Months = Periods[period.SelectedIndex] },
                    LocalLimit = (long)localLimit.Value,
                    NetworkLimit = (long)networkLimit.Value,
                    Automatic = automatic.Checked
                };
                c.Save();
                // Confirmar com o destino à vista autoriza começar um backup novo nele. Uma sincronização com os
                // destinos antigos para aqui e recomeça com os novos.
                await Task.Run(() =>
                {
                    var missing = reachable.Where(d => !Repository.Exists(Config.ResolveRepository(d))).SelectMany(Config.RepositoryCandidates).ToList();
                    BackupRunner.Stop(Job.Sync);
                    AppPaths.UpdateState(state =>
                    {
                        state.Set("error", "");
                        state.Set("syncerror", "");
                        var known = state.GetAll("repository").Where(r => !missing.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
                        state.Remove("repository");
                        foreach (var r in known) state.Add("repository", r);
                    });
                    Watcher.Apply(c.Automatic);
                });
                if (!Visible) return;
                DialogResult = DialogResult.OK;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException)
            {
                if (Visible) MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                busy = false;
                UseWaitCursor = false;
            }
        }
    }
}
