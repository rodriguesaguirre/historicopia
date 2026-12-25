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
    /// <summary>Traz para este computador as pastas de um backup e passa a continuá-lo daqui, com o histórico.</summary>
    internal sealed class RecoverForm : DialogBase
    {
        private const int Wide = 616;

        private readonly TextBox location = new TextBox { Width = Wide - 112, Margin = new Padding(0, 3, 8, 0) };
        private readonly ComboBox backups = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260, FlatStyle = FlatStyle.System, Margin = new Padding(0, 0, 12, 0) };
        private readonly Label info = new Label { AutoSize = true, MaximumSize = new Size(Wide - 272, 0), Margin = new Padding(0, 4, 0, 0), UseMnemonic = false };
        private readonly FileListView folders = new FileListView { Size = new Size(Wide, 170), CheckBoxes = true, ShowItemToolTips = true, MultiSelect = false, Margin = new Padding(0, 0, 0, 6) };
        private readonly Button recover, change;
        private Recovery recovery;
        private string loaded;      // o que está escrito em "location" e já foi procurado
        private List<string> found = new List<string>();
        private int turn;
        private bool working, closed;

        public RecoverForm(string start) : base(L.T("Recuperar em um computador novo", "Recover on a new computer"))
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            location.Text = start ?? "";
            folders.Columns.Add(L.T("Pasta no backup", "Folder in the backup"), 240);
            folders.Columns.Add(L.T("Recuperar em", "Recover to"), 270);
            folders.Columns.Add(L.T("Tamanho", "Size"), 80, HorizontalAlignment.Right);

            var browse = MakeButton(L.T("&Procurar…", "&Browse…"), (s, e) =>
            {
                var p = FolderPicker.Show(this, L.T("Escolha a pasta onde está o backup", "Choose the folder where the backup is"), false, location.Text);
                if (p.Length == 0) return;
                location.Text = p[0];
                Search();
            });
            browse.AutoSize = false; browse.Size = new Size(104, 28); browse.Margin = new Padding(0);
            change = MakeButton(L.T("&Mudar o lugar…", "Change &location…"), (s, e) => ChangeTarget());
            recover = MakeButton(L.T("&Recuperar", "&Recover"), (s, e) => Accept());
            var cancel = MakeButton(L.T("Cancelar", "Cancel"), null, DialogResult.Cancel);
            cancel.Margin = new Padding(0);
            var bottom = Row(recover, cancel);
            bottom.Anchor = AnchorStyles.Right;
            bottom.Margin = new Padding(0, 16, 0, 0);

            var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Location = new Point(12, 12) };
            layout.Controls.Add(Title(L.T("&Onde está o backup (por exemplo, \\\\servidor\\pasta)", "&Where the backup is (for example, \\\\server\\folder)"), 0));
            layout.Controls.Add(Row(location, browse));
            layout.Controls.Add(Title(L.T("&Backup do computador", "Backup from &computer"), 10));
            layout.Controls.Add(Row(backups, info));
            layout.Controls.Add(Title(L.T("Pastas a r&ecuperar", "F&olders to recover"), 12));
            layout.Controls.Add(folders);
            layout.Controls.Add(change);
            var note = new Label
            {
                AutoSize = true, MaximumSize = new Size(Wide, 0), Margin = new Padding(0, 10, 0, 0),
                Text = L.T("As pastas voltam como estavam na última alteração guardada, e este computador passa a continuar o mesmo backup: todas as versões ", "The folders come back as they were at the last saved change, and this computer continues the same backup: all earlier ") +
                       L.T("anteriores continuam na linha do tempo. O computador antigo deixa de gravar nele. As pastas desmarcadas ficam no histórico como excluídas.", "versions stay on the timeline. The old computer stops writing to it. Folders you clear stay in the history as deleted.")
            };
            layout.Controls.Add(note);
            layout.Controls.Add(bottom);
            Controls.Add(layout);

            location.TextChanged += (s, e) => UpdateButtons();
            location.Leave += (s, e) => Search();
            backups.SelectedIndexChanged += (s, e) => { if (backups.SelectedIndex >= 0) Load(found[backups.SelectedIndex]); };
            folders.SelectedIndexChanged += (s, e) => UpdateButtons();
            folders.ItemChecked += (s, e) => UpdateButtons();
            folders.DoubleClick += (s, e) => ChangeTarget();
            AcceptButton = recover;
            CancelButton = cancel;
            Theme.Apply(this);
            note.ForeColor = info.ForeColor = Theme.Muted;
            UpdateButtons();
        }

        private static Label Title(string text, int top) => new Label { Text = text, AutoSize = true, Margin = new Padding(0, top, 0, 5) };

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Search();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (working) e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closed = true;
            Release();
            base.OnFormClosed(e);
        }

        private void Release()
        {
            var old = recovery;
            recovery = null;
            if (old != null) Task.Run(() => { try { old.Dispose(); } catch (IOException) { } });
        }

        private static bool Expected(Exception e) =>
            e is IOException || e is UnauthorizedAccessException || e is InvalidDataException || e is ArgumentException || e is FormatException || e is NotSupportedException;

        private void UpdateButtons()
        {
            change.Enabled = !working && folders.SelectedIndices.Count == 1;
            recover.Enabled = !working && (location.Text.Trim() != (loaded ?? "") || (recovery != null && folders.CheckedItems.Count > 0));
        }

        // ---------------------------------------------------------------- escolha do backup

        /// <summary>Procura os backups da pasta indicada. A rede pode demorar; a janela continua viva.</summary>
        private async void Search()
        {
            string folder = location.Text.Trim();
            if (closed || working || folder == loaded) return;
            loaded = folder;
            int mine = ++turn;
            Release();
            found = new List<string>();
            backups.Items.Clear();
            folders.Items.Clear();
            info.Text = "";
            UpdateButtons();
            if (folder.Length == 0) return;
            info.Text = L.T("Procurando…", "Searching…");
            string problem = null;
            var list = new List<string>();
            try
            {
                if (!Path.IsPathRooted(folder)) throw new IOException(L.T("Informe o caminho completo.", "Enter the full path."));
                folder = Config.NormalizeFolder(folder);
                bool available = await Task.Run(() => BackupRunner.IsAvailable(folder));
                if (closed || mine != turn) return;
                if (!available && folder.StartsWith(@"\\"))
                {
                    IntPtr owner = Handle;
                    await Task.Run(() => NetworkShare.Connect(owner, folder));
                    available = await Task.Run(() => BackupRunner.IsAvailable(folder));
                }
                if (!available) problem = L.T("Esta pasta não está acessível.", "This folder is not accessible.");
                else
                {
                    list = await Task.Run(() => Recovery.Find(folder));
                    if (list.Count == 0) problem = L.T("Não há um backup do ", "There is no backup made by ") + AppPaths.AppName + L.T(" nesta pasta.", " in this folder.");
                }
            }
            catch (Exception e) when (Expected(e)) { problem = e.Message; }
            if (closed || mine != turn) return;
            info.Text = problem ?? "";
            found = list;
            backups.Items.AddRange(list.Select(r => (object)Path.GetFileName(r.TrimEnd('\\'))).ToArray());
            // Com vários computadores, quem escolhe é o usuário.
            if (list.Count == 1) backups.SelectedIndex = 0;
            else if (list.Count > 1) info.Text = L.T("Há ", "There are ") + list.Count + L.T(" backups aqui. Escolha um.", " backups here. Choose one.");
        }

        private new async void Load(string root)
        {
            int mine = ++turn;
            Release();
            folders.Items.Clear();
            info.Text = L.T("Abrindo o histórico…", "Opening the history…");
            UpdateButtons();
            Recovery opened = null;
            string problem = null;
            try { opened = await Task.Run(() => Recovery.Open(root)); }
            catch (Exception e) when (Expected(e)) { problem = L.T("Não foi possível abrir: ", "Could not open: ") + e.Message; }
            if (closed || mine != turn) { opened?.Dispose(); return; }
            if (opened != null && opened.Roots.Count == 0) { problem = L.T("Este backup está vazio.", "This backup is empty."); opened.Dispose(); opened = null; }
            if (opened == null) { info.Text = problem; UpdateButtons(); return; }

            recovery = opened;
            var targets = Recovery.Suggest(opened.Roots.Select(r => r.Name));
            for (int i = 0; i < opened.Roots.Count; i++)
            {
                var r = opened.Roots[i];
                folders.Items.Add(new ListViewItem(new[] { r.Name, targets[i], Format.Size(r.Size) }, ShellIcons.Get(r.Name, true).Key) { Checked = true, Name = r.Name });
            }
            info.Text = opened.Roots.Sum(r => r.FileCount).ToString("N0") + L.T(" arquivos, ", " files, ") + Format.Size(opened.Roots.Sum(r => r.Size)) +
                        L.T(". Última alteração: ", ". Last change: ") + opened.History.LastTime.ToLocalTime().ToString("g") + ".";
            UpdateButtons();
        }

        private void ChangeTarget()
        {
            if (working || folders.SelectedItems.Count == 0) return;
            var item = folders.SelectedItems[0];
            var p = FolderPicker.Show(this, L.T("Onde recuperar ", "Where to recover ") + item.Text, false, item.SubItems[1].Text);
            if (p.Length > 0) item.SubItems[1].Text = Config.NormalizeFolder(p[0]);
        }

        // ---------------------------------------------------------------- recuperação

        private DialogResult Ask(string text, MessageBoxButtons buttons, MessageBoxIcon icon) => MessageBox.Show(this, text, Text, buttons, icon, MessageBoxDefaultButton.Button2);

        /// <summary>Unidades em que tudo pode não caber. Só um aviso: o que já estiver lá não ocupa espaço de novo.</summary>
        private static string Crowded(IEnumerable<KeyValuePair<Entry, string>> items)
        {
            foreach (var g in items.GroupBy(i => Path.GetPathRoot(i.Value), StringComparer.OrdinalIgnoreCase).Where(g => !g.Key.StartsWith(@"\\")))
            {
                long need = g.Sum(i => i.Key.Size);
                try
                {
                    long free = new DriveInfo(g.Key).AvailableFreeSpace;
                    if (need > free) return L.T("São ", "") + Format.Size(need) + L.T(" para recuperar em ", " to recover to ") + g.Key + L.T(", que tem ", ", which has ") + Format.Size(free) + L.T(" livres.", " free.");
                }
                catch (IOException) { return L.T("A unidade ", "Drive ") + g.Key + L.T(" não está disponível.", " is not available."); }
            }
            return null;
        }

        private async void Accept()
        {
            if (working) return;
            if (location.Text.Trim() != loaded) { Search(); return; }
            var source = recovery;
            if (source == null) return;
            var targets = folders.CheckedItems.Cast<ListViewItem>().ToDictionary(i => i.Name, i => i.SubItems[1].Text, StringComparer.OrdinalIgnoreCase);
            string problem = source.Problem(targets);
            if (problem != null) { MessageBox.Show(this, problem, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            string crowded = Crowded(source.Items(targets));
            if (crowded != null && Ask(crowded + L.T("\n\nTentar mesmo assim?", "\n\nTry anyway?"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            var current = Config.Load();
            if (current.IsComplete && !(current.Destinations.Count == 1 && string.Equals(current.Destinations[0], source.Repo.Root, StringComparison.OrdinalIgnoreCase)) &&
                Ask(L.T("Este computador já guarda um backup em ", "This computer already keeps a backup at ") + string.Join(L.T(" e ", " and "), current.Destinations) + ".\n\n" +
                    L.T("Ele deixará de ser usado, mas não será apagado. As pastas monitoradas hoje passam a ser guardadas no backup recuperado.\n\nContinuar?", "It will no longer be used, but it will not be deleted. The folders monitored today will be saved in the recovered backup.\n\nContinue?"),
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            bool done = false;
            SetWorking(true);
            try
            {
                await Task.Run(() => source.Begin(targets));
                for (; ; )
                {
                    var r = RestoreDialog.Execute(this, L.T("Recuperando", "Recovering"), source.Repo, DateTime.Now, source.Items(targets), out bool completed);
                    foreach (var x in r.Errors) Log.Write(L.T("Recuperação: ", "Recovery: ") + x);
                    if (!completed)
                    {
                        MessageBox.Show(this, (r.Errors.Count > 0 ? L.T("A recuperação parou: ", "Recovery stopped: ") + r.Errors.Last() : L.T("Recuperação interrompida.", "Recovery interrupted.")) +
                            L.T("\n\nO backup não foi alterado. Ao repetir, os arquivos já recuperados são pulados.", "\n\nThe backup was not changed. When you try again, files already recovered are skipped."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        break;
                    }
                    if (r.Errors.Count > 0)
                    {
                        var answer = Ask(r.Errors.Count.ToString("N0") + L.T(" item(ns) não puderam ser recuperados:\n\n", " item(s) could not be recovered:\n\n") + string.Join("\n", r.Errors.Take(8)) +
                            L.T("\n\nConcluir mesmo assim? Eles ficam no histórico como excluídos e podem ser restaurados depois.\n\n", "\n\nFinish anyway? They stay in the history as deleted and can be restored later.\n\n") +
                            L.T("Sim: concluir.  Não: tentar de novo.  Cancelar: deixar para depois.", "Yes: finish.  No: try again.  Cancel: leave it for later."), MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                        if (answer == DialogResult.No) continue;
                        if (answer != DialogResult.Yes) break;
                    }
                    await Task.Run(() => { source.Finish(targets); Watcher.Apply(true); });
                    done = true;
                    MessageBox.Show(this, (r.Restored == 1 ? L.T("1 arquivo recuperado.", "1 file recovered.") : r.Restored.ToString("N0") + L.T(" arquivos recuperados.", " files recovered.")) +
                        (r.AlreadyEqual > 0 ? "\n" + r.AlreadyEqual.ToString("N0") + L.T(" já estavam iguais ao backup.", " already matched the backup.") : "") +
                        (r.Skipped > 0 ? "\n" + r.Skipped.ToString("N0") + L.T(" mantidos como já estavam neste computador.", " kept as they already were on this computer.") : "") +
                        L.T("\n\nO monitoramento já está ligado e o histórico anterior está na linha do tempo. Para guardar também uma cópia em uma pasta local, escolha-a nas Configurações.", "\n\nMonitoring is already on and the earlier history is on the timeline. To also keep a copy in a local folder, choose it in Settings."),
                        Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    break;
                }
            }
            catch (Exception e) when (Expected(e))
            {
                MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            SetWorking(false);
            if (done) { DialogResult = DialogResult.OK; return; }

            // Solta o backup e religa o que estava funcionando antes.
            string root = source.Repo.Root;
            Release();
            try { await Task.Run(() => Watcher.Ensure()); }
            catch (Exception e) when (Expected(e)) { Log.Write(e.Message); }
            if (!closed) Reopen(root);
        }

        private void SetWorking(bool on)
        {
            working = UseWaitCursor = on;
            location.Enabled = backups.Enabled = folders.Enabled = !on;
            UpdateButtons();
        }

        /// <summary>Volta à janela pronta para repetir, com as mesmas escolhas.</summary>
        private async void Reopen(string root)
        {
            int mine = ++turn;
            Recovery opened = null;
            try { opened = await Task.Run(() => Recovery.Open(root)); }
            catch (Exception e) when (Expected(e)) { if (!closed) info.Text = L.T("Não foi possível abrir: ", "Could not open: ") + e.Message; }
            if (closed || mine != turn) { opened?.Dispose(); return; }
            recovery = opened;
            UpdateButtons();
        }
    }
}
