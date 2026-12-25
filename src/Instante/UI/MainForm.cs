using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Instante.Core;

namespace Instante.UI
{
    /// <summary>Linha do tempo à esquerda, arquivos do momento escolhido à direita.</summary>
    internal sealed class MainForm : Form
    {
        private readonly TreeView timeline = new TreeView { Dock = DockStyle.Fill, HideSelection = false, FullRowSelect = true, ShowLines = false, BorderStyle = BorderStyle.None, ItemHeight = 24 };
        private readonly FileListView files = new FileListView { Dock = DockStyle.Fill, VirtualMode = true, BorderStyle = BorderStyle.None };
        private readonly TextBox address = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 0) };
        private readonly Label status = new Label { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, Margin = new Padding(0) };
        private readonly ProgressBar bar = new ProgressBar { Width = 160, Height = 16, Visible = false, Anchor = AnchorStyles.Right };
        private readonly Button restore, restoreTo, versions, up;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
        private readonly string tempDir = Path.Combine(AppPaths.Temp, AppPaths.FileName + "-" + Process.GetCurrentProcess().Id);
        private readonly RegisteredWaitHandle showWait;

        /// <summary>Um item da linha do tempo: o estado atual, um registro do diário ou uma cópia completa.</summary>
        private sealed class Moment
        {
            public DateTime TimeUtc;          // MaxValue = agora
            public Snapshot Snapshot;
            public Commit Commit;
            public DateTime Time => IsNow ? DateTime.Now : TimeUtc.ToLocalTime();
            public bool IsNow => TimeUtc == DateTime.MaxValue;
        }

        private static readonly Moment Present = new Moment { TimeUtc = DateTime.MaxValue };

        private History history;
        private string otherRepository;       // backup aberto só para consulta
        private List<Moment> moments = new List<Moment>();
        private Moment current = Present;
        private List<string> path = new List<string>();
        private List<Entry> entries = new List<Entry>();
        private int sortColumn, loading;
        private bool ascending = true, filling;
        private string lastRun;
        private bool offline;                 // destino fora do ar: só avisa na tela e tenta de novo sozinho
        private bool restoring, wasVerifying;
        private DateTime nextProbe, nextMonitorCheck;
        private bool monitoring = true;
        private int pendingSync;
        private string openedDestination;

        private Repository Repo => history?.Repo;
        public MainForm(WaitHandle show)
        {
            Text = AppPaths.AppName;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1000, 620);
            MinimumSize = new Size(720, 420);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;

            var settings = DialogBase.MakeButton(L.T("&Configurações…", "&Settings…"), (s, e) => OpenSettings(false));
            var more = DialogBase.MakeButton(L.T("&Mais ▾", "&More ▾"));
            more.Click += (s, e) => MoreMenu().Show(more, new Point(0, more.Height));
            restore = DialogBase.MakeButton(L.T("&Restaurar", "&Restore"), (s, e) => RestoreSelected(false));
            restoreTo = DialogBase.MakeButton(L.T("Restaurar &para…", "Restore &to…"), (s, e) => RestoreSelected(true));
            versions = DialogBase.MakeButton(L.T("&Versões…", "&Versions…"), (s, e) => ShowVersions());
            up = DialogBase.MakeButton("↑", (s, e) => GoUp());
            up.AutoSize = false; up.MinimumSize = Size.Empty; up.Size = new Size(36, 28); up.AccessibleName = L.T("Pasta acima", "Parent folder");

            files.Columns.Add(L.T("Nome", "Name"), 320);
            files.Columns.Add(L.T("Data de modificação", "Date modified"), 140);
            files.Columns.Add(L.T("Tipo", "Type"), 190);
            files.Columns.Add(L.T("Tamanho", "Size"), 90, HorizontalAlignment.Right);
            files.RetrieveVirtualItem += (s, e) => e.Item = MakeItem(entries[e.ItemIndex]);
            files.SelectedIndexChanged += (s, e) => UpdateButtons();
            files.VirtualItemsSelectionRangeChanged += (s, e) => UpdateButtons();
            files.ItemActivate += (s, e) => OpenSelected();
            files.ColumnClick += (s, e) => { ascending = e.Column != sortColumn || !ascending; sortColumn = e.Column; ShowEntries(entries); };
            files.SearchForVirtualItem += (s, e) =>
            {
                for (int i = 0; i < entries.Count && e.Text != null; i++)
                {
                    int at = (e.StartIndex + i) % entries.Count;
                    if (entries[at].Name.StartsWith(e.Text, StringComparison.CurrentCultureIgnoreCase)) { e.Index = at; return; }
                }
            };
            files.ContextMenu = FileMenu();
            timeline.AfterSelect += async (s, e) => { if (!filling && e.Node.Tag is Moment x) { current = x; await Navigate(path); } };
            timeline.BeforeExpand += (s, e) => (e.Node.Tag as Action)?.Invoke();
            timeline.NodeMouseDoubleClick += (s, e) => { if (e.Node.Tag is Moment x) ShowChange(x); };
            timeline.NodeMouseClick += (s, e) => { if (e.Button == MouseButtons.Right) timeline.SelectedNode = e.Node; };
            timeline.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) DeleteSelectedSnapshot(); };
            timeline.ContextMenu = TimelineMenu();
            address.KeyDown += async (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await Navigate(ParsePath(address.Text)); } };

            var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(10, 10, 10, 8) };
            top.ColumnStyles.Add(new ColumnStyle()); top.ColumnStyles.Add(new ColumnStyle());
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); top.ColumnStyles.Add(new ColumnStyle());
            status.Margin = new Padding(8, 0, 8, 0);
            top.Controls.AddRange(new Control[] { settings, more, status, bar });

            var nav = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(6, 0, 10, 6) };
            nav.ColumnStyles.Add(new ColumnStyle()); nav.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            nav.Controls.AddRange(new Control[] { up, address });
            var actions = DialogBase.Row(restore, restoreTo, versions);
            actions.Dock = DockStyle.Bottom;
            actions.Padding = new Padding(6, 8, 10, 10);

            var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, Size = new Size(1000, 500), SplitterDistance = 250 };
            split.Panel1.Padding = new Padding(10, 0, 0, 10);
            split.Panel1.Controls.Add(timeline);
            split.Panel2.Controls.Add(files);
            split.Panel2.Controls.Add(nav);
            split.Panel2.Controls.Add(actions);
            Controls.Add(split);
            Controls.Add(top);
            Theme.Apply(this);
            UpdateButtons();

            timer.Tick += async (s, e) => await Poll();
            showWait = ThreadPool.RegisterWaitForSingleObject(show, (s, t) =>
            {
                try { BeginInvoke(new Action(() => { if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Activate(); })); }
                catch (InvalidOperationException) { } // fechando
            }, null, -1, false);
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            lastRun = AppPaths.Read(AppPaths.State).Get("lastrun");
            nextMonitorCheck = DateTime.UtcNow.AddSeconds(20); // dá tempo de o monitor iniciar
            timer.Start();
            // Antes de qualquer mudança: quem não concorda sai sem que nada tenha sido alterado.
            if (!NoticeDialog.Accepted)
                using (var d = new NoticeDialog(true))
                    if (d.ShowDialog(this) != DialogResult.OK) { Close(); return; }
            if (StorePackage.CanImport) await ImportFormer();
            if (!Config.Load().IsComplete) { OpenSettings(true); return; }
            var ensure = Task.Run(() => Watcher.Ensure());
            await LoadRepository();
            try { await ensure; } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Write(ex.Message); }
        }

        /// <summary>A versão da Store encontrou as configurações da versão avulsa.</summary>
        private async Task ImportFormer()
        {
            if (MessageBox.Show(this, L.T("Este computador já usa o ", "This computer already uses ") + AppPaths.AppName + L.T(" instalado fora da Microsoft Store.\n\n", " installed outside the Microsoft Store.\n\n") +
                    L.T("Trazer as configurações dele e continuar o mesmo histórico? A outra versão deixa de monitorar e pode ser apagada depois.", "Bring its settings and continue the same history? The other version will stop monitoring and can be deleted later."),
                    AppPaths.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            UseWaitCursor = true;
            try { await Task.Run(() => StorePackage.Import(StorePackage.FormerDataDir, Scheduler.RemoveTasks)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { ShowError(ex.Message); }
            finally { UseWaitCursor = false; }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            showWait.Unregister(null);
            timer.Stop();
            var closing = Repo;
            Task.Run(() => closing?.Dispose()); // não espera a rede para fechar
            try
            {
                if (Directory.Exists(tempDir))
                {
                    foreach (var f in Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(tempDir, true);
                }
            }
            catch (IOException) { } // algum arquivo ainda está aberto em outro programa
            catch (UnauthorizedAccessException) { }
            base.OnFormClosed(e);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == (Keys.Alt | Keys.Up) || (key == Keys.Back && files.Focused)) { GoUp(); return true; }
            if (key == Keys.F5) { _ = LoadRepository(); return true; }
            if (key == (Keys.Control | Keys.A) && files.Focused)
            {
                for (int i = 0; i < entries.Count; i++) files.SelectedIndices.Add(i);
                return true;
            }
            return base.ProcessCmdKey(ref msg, key);
        }

        // ---------------------------------------------------------------- linha do tempo

        private async Task LoadRepository()
        {
            int turn = ++loading;
            string other = otherRepository;
            var config = Config.Load();
            if (history == null && config.IsComplete) status.Text = L.T("Abrindo o histórico…", "Opening the history…");
            try
            {
                var old = history;
                bool away = false, reconnect = offline; // depois de uma queda, os arquivos abertos não servem mais
                string from = null;
                List<Moment> list = null;
                int pending = 0;
                var opened = await Task.Run(() =>
                {
                    if (other == null && !config.IsComplete) return null;
                    away = true;
                    foreach (string folder in other != null ? new List<string> { other } : config.Destinations)
                    {
                        if (!BackupRunner.IsAvailable(folder)) continue;
                        away = false;
                        string root = other ?? Config.ResolveRepository(folder);
                        if (!Repository.Exists(root)) continue; // pasta local recém-escolhida: até a primeira cópia, mostra a da rede
                        from = folder;
                        var h = old;
                        if (!reconnect && old != null && old.Repo.Root == root && old.Repo.Stamp == Repository.ReadStamp(root)) old.Refresh();
                        else h = new History(Repository.Open(root, AppPaths.Cache));
                        list = h.Snapshots.Where(s => s.HasChanges || s.Manual).Select(s => new Moment { TimeUtc = s.TimeUtc, Snapshot = s })
                            .Concat(h.Commits.Where(c => c.Visible.Any()).Select(c => new Moment { TimeUtc = c.TimeUtc, Commit = c }))
                            .OrderByDescending(x => x.TimeUtc).ToList();
                        if (other == null) pending = Synchronizer.Pending(config, AppPaths.Read(AppPaths.State), h);
                        return h;
                    }
                    return null;
                });
                if (away)
                {
                    if (turn == loading) SetOffline();
                    return;
                }
                if (turn != loading) { if (opened != old) _ = Task.Run(() => opened?.Repo.Dispose()); return; }
                if (opened != old) { history = opened; _ = Task.Run(() => old?.Repo.Dispose()); }
                offline = false;
                openedDestination = from;
                pendingSync = pending;
                moments = list ?? new List<Moment>();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException || e is FormatException)
            {
                if (turn == loading && !await AllAway()) status.Text = L.T("Não foi possível abrir o histórico: ", "Could not open the history: ") + e.Message;
                return;
            }
            Text = otherRepository == null ? AppPaths.AppName : otherRepository + " - " + AppPaths.AppName;
            FillTimeline();
            await Navigate(path);
            ShowState();
        }
        private void SetOffline()
        {
            offline = true;
            nextProbe = DateTime.UtcNow.AddSeconds(30);
            ShowState();
        }

        /// <summary>Confere, fora da thread da janela, se não há destino no ar. Nesse caso basta o aviso na tela.</summary>
        private async Task<bool> AllAway()
        {
            var folders = otherRepository != null ? new List<string> { otherRepository } : Config.Load().Destinations;
            if (folders.Count == 0 || await Task.Run(() => folders.Any(BackupRunner.IsAvailable))) return false;
            SetOffline();
            return true;
        }

        /// <summary>O backup aberto saiu do ar? Se houver outro destino, passa a mostrar o dele.</summary>
        private async Task<bool> WentOffline()
        {
            string folder = openedDestination;
            if (folder != null && await Task.Run(() => BackupRunner.IsAvailable(folder))) return false;
            if (await AllAway()) return true;
            if (folder == null) return false;
            await LoadRepository();
            return true;
        }

        /// <summary>Mostra o erro, a menos que a causa seja só o destino fora do ar.</summary>
        private async Task Report(Exception e)
        {
            if (!await WentOffline()) ShowError(e.Message);
        }

        private void FillTimeline()
        {
            var keep = current;
            // Mantém o que o usuário estava vendo, mesmo que tenham chegado novas versões.
            current = keep.IsNow ? Present : moments.FirstOrDefault(m => m.TimeUtc == keep.TimeUtc) ?? Present;
            filling = true;
            timeline.BeginUpdate();
            bool first = timeline.Nodes.Count == 0;
            var expanded = new HashSet<string>(AllNodes(timeline.Nodes).Where(n => n.IsExpanded).Select(n => n.Name));
            string top = timeline.TopNode?.Name;
            timeline.Nodes.Clear();
            if (history != null) timeline.Nodes.Add(new TreeNode(L.T("Agora", "Now")) { Name = "now", Tag = Present });

            foreach (var group in moments.GroupBy(m => GroupName(m.Time)))
            {
                var items = group.ToList();
                bool recent = items[0].Time.Date >= DateTime.Today.AddDays(-1);
                AddGroup(timeline.Nodes, group.Key, items, recent ? 0 : 1, first && (recent || moments.Count < 200), expanded);
            }
            if (current.IsNow) { if (timeline.Nodes.Count > 0) timeline.SelectedNode = timeline.Nodes[0]; }
            else Reveal(current);
            var topNode = top == null ? null : AllNodes(timeline.Nodes).FirstOrDefault(n => n.Name == top);
            if (topNode != null) timeline.TopNode = topNode; else timeline.SelectedNode?.EnsureVisible();
            timeline.EndUpdate();
            filling = false;
        }

        private static IEnumerable<TreeNode> AllNodes(TreeNodeCollection nodes) =>
            nodes.Cast<TreeNode>().SelectMany(n => new[] { n }.Concat(AllNodes(n.Nodes)));

        /// <summary>Um mês (level 1) contém dias; um dia (level 0) contém momentos. O conteúdo só é criado ao expandir.</summary>
        private void AddGroup(TreeNodeCollection parent, string text, List<Moment> items, int level, bool open, HashSet<string> expanded)
        {
            var node = new TreeNode(text) { Name = level + items[0].Time.ToString(level == 0 ? "yyyyMMdd" : "yyyyMM") };
            node.Tag = new Action(() =>
            {
                node.Tag = null;
                node.Nodes.Clear();
                if (level == 0) node.Nodes.AddRange(items.Select(MakeMoment).ToArray());
                else
                    foreach (var day in items.GroupBy(m => m.Time.Date))
                        AddGroup(node.Nodes, day.Key.ToString("dddd, d", L.Culture), day.ToList(), 0, open, expanded);
            });
            node.Nodes.Add("");
            parent.Add(node);
            if (open || expanded.Contains(node.Name)) node.Expand();
        }

        private static TreeNode MakeMoment(Moment m)
        {
            string what;
            if (m.Snapshot != null)
            {
                long n = m.Snapshot.NewFiles + m.Snapshot.ChangedFiles + m.Snapshot.DeletedFiles;
                what = (m.Snapshot.Manual ? "manual  " : "") + (n == 0 ? L.T("sem alterações", "no changes") : Count(n));
            }
            else
            {
                var changes = m.Commit.Visible.ToList();
                what = changes.Count > 1 ? Count(changes.Count) : LeafName(changes[0].Path.Last()) + (changes[0].Kind == ChangeKind.Delete ? L.T(" (excluído)", " (deleted)") : changes[0].IsNew ? L.T(" (novo)", " (new)") : "");
            }
            return new TreeNode(m.Time.ToString("HH:mm:ss") + "  " + what) { Name = "m" + m.TimeUtc.Ticks, Tag = m };
        }

        private static string Count(long n) => n == 1 ? L.T("1 alteração", "1 change") : n.ToString("N0") + L.T(" alterações", " changes");

        /// <summary>Seleciona um momento, abrindo o mês e o dia dele.</summary>
        private void Reveal(Moment m)
        {
            var nodes = timeline.Nodes;
            foreach (string name in new[] { "1" + m.Time.ToString("yyyyMM"), "0" + m.Time.ToString("yyyyMMdd"), "m" + m.TimeUtc.Ticks })
            {
                var node = nodes.Cast<TreeNode>().FirstOrDefault(n => n.Name == name);
                if (node == null) continue; // hoje e ontem não ficam dentro de um mês
                if (name[0] == 'm') timeline.SelectedNode = node; else node.Expand();
                nodes = node.Nodes;
            }
        }

        private static string GroupName(DateTime t)
        {
            if (t.Date == DateTime.Today) return L.T("Hoje", "Today");
            if (t.Date == DateTime.Today.AddDays(-1)) return L.T("Ontem", "Yesterday");
            string month = t.ToString("Y", L.Culture);
            return char.ToUpper(month[0], L.Culture) + month.Substring(1);
        }

        /// <summary>Vai até o arquivo alterado naquele momento.</summary>
        private async void ShowChange(Moment m)
        {
            var c = m.Commit?.Visible.FirstOrDefault();
            if (c == null) return;
            await Navigate(c.Path.Take(c.Path.Length - 1).ToList());
            Select(c.Path.Last());
        }

        // ---------------------------------------------------------------- navegação

        private static bool ShowDeleted
        {
            get => AppPaths.Read(AppPaths.State).GetLong("hidedeleted") == 0;
            set => AppPaths.UpdateState(s => s.Set("hidedeleted", value ? 0 : 1));
        }

        /// <summary>
        /// Abre uma pasta no momento atual da linha do tempo, com o que já tinha sido excluído dela. Uma pasta excluída
        /// aparece como estava logo antes da exclusão; se nunca existiu até ali, abre a mais próxima acima.
        /// </summary>
        private async Task Navigate(List<string> target)
        {
            int turn = ++loading;
            var time = current.TimeUtc;
            var source = history;
            if (source == null)
            {
                path = new List<string>(); address.Text = "";
                ShowEntries(new List<Entry>());
                return;
            }
            try
            {
                var result = await Task.Run(() =>
                {
                    bool deleted = ShowDeleted;
                    var at = new List<string>();
                    var items = (time == DateTime.MaxValue ? source.Now() : source.At(time)).Roots();
                    DateTime? gone = null;
                    foreach (var name in target)
                    {
                        Func<Entry, bool> match = x => x.IsDirectory && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase);
                        var next = items.FirstOrDefault(match);
                        if (next == null)
                        {
                            var old = deleted ? source.DeletedIn(at, time, items).FirstOrDefault(match) : null;
                            if (old == null) break;
                            gone = old.DeletedUtc;
                            time = gone.Value.AddTicks(-1);
                            var folder = at.Concat(new[] { old.Name }).ToList();
                            next = source.BeforeDeletion(folder, gone.Value).Find(folder);
                            if (next == null || !next.IsDirectory) break;
                        }
                        items = source.Repo.Children(next);
                        at.Add(next.Name);
                    }
                    if (gone != null) foreach (var e in items) e.DeletedUtc = gone;
                    if (deleted) items.AddRange(source.DeletedIn(at, time, items));
                    return new KeyValuePair<List<string>, List<Entry>>(at, items);
                });
                if (turn != loading) return;
                bool moved = !path.SequenceEqual(result.Key);
                path = result.Key;
                address.Text = FullPath(path);
                var chosen = moved ? null : new HashSet<string>(Selected().Select(e => e.Name));
                int top = !moved && entries.Count > 0 ? files.TopItem?.Index ?? 0 : 0;
                ShowEntries(result.Value);
                if (entries.Count == 0) return;
                files.EnsureVisible(entries.Count - 1);
                files.EnsureVisible(Math.Min(top, entries.Count - 1));
                if (chosen != null)
                    for (int i = 0; i < entries.Count; i++) if (chosen.Contains(entries[i].Name)) files.SelectedIndices.Add(i);
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
            {
                if (turn == loading) await Report(e);
            }
        }

        /// <summary>Do diário só vem a lista do que saiu; o conteúdo de uma pasta excluída está no estado anterior.</summary>
        private static Entry Resolve(History source, List<string> folder, Entry e)
        {
            if (!e.IsDirectory || e.DeletedUtc == null) return e;
            var full = folder.Concat(new[] { e.Name }).ToList();
            return source.BeforeDeletion(full, e.DeletedUtc.Value).Find(full) ?? e;
        }
        private static string FullPath(IEnumerable<string> parts) =>
            string.Join("\\", parts.Select(p => p.TrimEnd('\\')));

        private string TargetOf(Entry e) => path.Count == 0 ? e.Name : FullPath(path) + "\\" + e.Name;

        private List<string> ParsePath(string text)
        {
            text = text.Trim().TrimEnd('\\');
            // As raízes são as pastas monitoradas; descobre a qual delas o caminho digitado pertence.
            if (path.Count > 0 && Config.IsInside(text, path[0])) return Split(text, path[0]);
            var roots = path.Count == 0 ? entries.Select(e => e.Name) : Config.Load().Sources;
            string root = roots.FirstOrDefault(r => Config.IsInside(text, r));
            return root == null ? new List<string>() : Split(text, root);
        }

        private static List<string> Split(string text, string root)
        {
            var parts = new List<string> { root };
            string rest = text.Length > root.TrimEnd('\\').Length ? text.Substring(root.TrimEnd('\\').Length) : "";
            parts.AddRange(rest.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries));
            return parts;
        }

        private async void GoUp()
        {
            if (path.Count == 0) return;
            string from = path.Last();
            await Navigate(path.Take(path.Count - 1).ToList());
            Select(from);
        }

        private void Select(string name)
        {
            int i = entries.FindIndex(e => e.Name == name);
            if (i >= 0) { files.SelectedIndices.Clear(); files.SelectedIndices.Add(i); files.FocusedItem = files.Items[i]; files.EnsureVisible(i); }
        }
        private ListViewItem MakeItem(Entry e)
        {
            var shell = ShellIcons.Get(e.Name, e.IsDirectory);
            var item = new ListViewItem(new[]
            {
                e.Name, e.ModifiedUtc > 0 ? e.Modified.ToString("g") : "",
                e.DeletedUtc == null ? shell.Value : L.T("Excluído em ", "Deleted on ") + e.DeletedUtc.Value.ToLocalTime().ToString("g"), Format.Size(e.Size)
            }, shell.Key);
            if (e.DeletedUtc != null) item.ForeColor = Theme.Muted;
            return item;
        }
        private void SortEntries()
        {
            Comparison<Entry> by;
            switch (sortColumn)
            {
                case 1: by = (a, b) => a.ModifiedUtc.CompareTo(b.ModifiedUtc); break;
                case 2: by = (a, b) => string.Compare(ShellIcons.Get(a.Name, a.IsDirectory).Value, ShellIcons.Get(b.Name, b.IsDirectory).Value, StringComparison.CurrentCultureIgnoreCase); break;
                case 3: by = (a, b) => a.Size.CompareTo(b.Size); break;
                default: by = (a, b) => StrCmpLogicalW(a.Name, b.Name); break;
            }
            int sign = ascending ? 1 : -1;
            entries.Sort((a, b) =>
            {
                if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
                int c = by(a, b) * sign;
                return c != 0 ? c : StrCmpLogicalW(a.Name, b.Name);
            });
        }

        [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string a, string b); // mesma ordem do Explorador

        private void ShowEntries(List<Entry> items)
        {
            files.BeginUpdate();
            // O controle pede itens a qualquer momento: zera a contagem antes de trocar a lista,
            // para ele nunca pedir uma posição que só existia na pasta anterior.
            files.SelectedIndices.Clear();
            files.VirtualListSize = 0;
            entries = items;
            SortEntries();
            files.VirtualListSize = entries.Count;
            files.EndUpdate();
            files.SetSortArrow(sortColumn, ascending);
            files.Invalidate();
            UpdateButtons();
        }

        private List<Entry> Selected() => files.SelectedIndices.Cast<int>().Where(i => i < entries.Count).Select(i => entries[i]).ToList();

        private void UpdateButtons()
        {
            int n = files.SelectedIndices.Count;
            restore.Enabled = restoreTo.Enabled = n > 0;
            versions.Enabled = n == 1 && files.SelectedIndices[0] < entries.Count && !entries[files.SelectedIndices[0]].IsDirectory;
            up.Enabled = path.Count > 0;
        }

        // ---------------------------------------------------------------- ações

        private ContextMenu FileMenu()
        {
            var open = new MenuItem(L.T("&Abrir", "&Open"), (s, e) => OpenSelected()) { DefaultItem = true };
            var r = new MenuItem(L.T("&Restaurar", "&Restore"), (s, e) => RestoreSelected(false));
            var to = new MenuItem(L.T("Restaurar &para…", "Restore &to…"), (s, e) => RestoreSelected(true));
            var v = new MenuItem(L.T("&Versões…", "&Versions…"), (s, e) => ShowVersions());
            var menu = new ContextMenu(new[] { open, new MenuItem("-"), r, to, new MenuItem("-"), v });
            menu.Popup += (s, e) =>
            {
                open.Enabled = files.SelectedIndices.Count == 1;
                r.Enabled = to.Enabled = restore.Enabled;
                v.Enabled = versions.Enabled;
            };
            return menu;
        }

        /// <summary>Cópias manuais feitas em versões anteriores do programa ficam até o usuário excluir.</summary>
        private Snapshot DeletableSnapshot => otherRepository == null && timeline.SelectedNode?.Tag is Moment m && m.Snapshot?.Manual == true ? m.Snapshot : null;

        private ContextMenu TimelineMenu()
        {
            var show = new MenuItem(L.T("&Mostrar o arquivo alterado", "&Show the changed file"), (s, e) => ShowChange(current)) { DefaultItem = true };
            var delete = new MenuItem(L.T("&Excluir esta cópia manual…", "&Delete this manual copy…"), (s, e) => DeleteSelectedSnapshot());
            var menu = new ContextMenu(new[] { show, delete });
            menu.Popup += (s, e) => { show.Enabled = current.Commit != null; delete.Visible = DeletableSnapshot != null; };
            return menu;
        }

        private async void DeleteSelectedSnapshot()
        {
            var target = DeletableSnapshot;
            if (target == null) return;
            if (MessageBox.Show(this, L.T("Excluir a cópia manual de ", "Delete the manual copy from ") + target.Time.ToString("G") + "?\n\n" +
                    (Config.Load().HasPair ? L.T("Ela sairá dos dois destinos. ", "It will be removed from both destinations. ") : "") + L.T("Versões de arquivos que só existem nela não poderão mais ser recuperadas. O restante do histórico não é afetado.", "File versions that exist only in it can no longer be recovered. The rest of the history is not affected."),
                    L.T("Excluir cópia", "Delete copy"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            UseWaitCursor = true;
            string root = Repo.Root;
            try { await Task.Run(() => BackupRunner.DeleteSnapshot(root, target)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException) { await Report(e); }
            finally { UseWaitCursor = false; }
            await LoadRepository();
        }

        private ContextMenu MoreMenu()
        {
            var menu = new ContextMenu();
            var config = Config.Load();
            menu.MenuItems.Add(new MenuItem(L.T("Mostrar itens e&xcluídos", "Show &deleted items"), async (s, e) => { ShowDeleted = !ShowDeleted; await Navigate(path); }) { Checked = ShowDeleted });
            menu.MenuItems.Add("-");
            if (config.HasPair && otherRepository == null)
                menu.MenuItems.Add(L.T("Abrir o &histórico da rede", "Open the network &history"), async (s, e) =>
                {
                    UseWaitCursor = true;
                    string found = await Task.Run(() =>
                    {
                        string root = BackupRunner.IsAvailable(config.Network) ? Config.ResolveRepository(config.Network) : null;
                        return root != null && Repository.Exists(root) ? root : null;
                    });
                    UseWaitCursor = false;
                    if (found == null) { ShowError(L.T("O histórico da rede não está disponível no momento.", "The network history is currently unavailable.")); return; }
                    otherRepository = found;
                    await Reset();
                });
            menu.MenuItems.Add(L.T("&Abrir outro backup…", "&Open another backup…"), (s, e) => OpenOther());
            if (otherRepository != null) menu.MenuItems.Add(L.T("&Voltar ao meu backup", "Return to &my backup"), async (s, e) => { otherRepository = null; await Reset(); });
            menu.MenuItems.Add(L.T("&Recuperar em um computador novo…", "&Recover on a new computer…"), (s, e) => OpenRecovery(otherRepository ?? config.Destinations.LastOrDefault()));
            menu.MenuItems.Add("-");
            if (config.HasPair)
                menu.MenuItems.Add(BackupRunner.IsRunning(Job.Sync) ? new MenuItem(L.T("Interromper &sincronização", "Stop &syncing"), (s, e) => BackupRunner.RequestCancel(Job.Sync))
                    : new MenuItem(L.T("&Sincronizar agora", "&Sync now"), (s, e) => Program.StartWorker("--sync")));
            menu.MenuItems.Add(BackupRunner.IsRunning(Job.Verify) ? new MenuItem(L.T("Interromper &verificação", "Stop &checking"), (s, e) => BackupRunner.RequestCancel(Job.Verify))
                : new MenuItem(L.T("Verificar &integridade", "Check &integrity"), (s, e) => Program.StartWorker("--verify")) { Enabled = Repo != null && otherRepository == null });
            menu.MenuItems.Add(new MenuItem(L.T("Ver re&gistro", "View &log"), (s, e) => Shell(AppPaths.Log)) { Enabled = File.Exists(AppPaths.Log) });
            menu.MenuItems.Add(L.T("S&obre e avisos…", "&About and notices…"), (s, e) => { using (var d = new NoticeDialog(false)) d.ShowDialog(this); });
            return menu;
        }
        private async void OpenOther()
        {
            var pick = FolderPicker.Show(this, L.T("Escolha a pasta de um backup do ", "Choose the folder of a backup made by ") + AppPaths.AppName);
            if (pick.Length == 0) return;
            var found = await Task.Run(() => Recovery.Find(pick[0]));
            if (found.Count == 0) { ShowError(L.T("Não há um backup do ", "There is no backup made by ") + AppPaths.AppName + L.T(" nesta pasta.", " in this folder.")); return; }
            if (found.Count > 1) { ShowError(L.T("Há mais de um backup aqui. Escolha a pasta de um deles:\n\n", "There is more than one backup here. Choose the folder of one of them:\n\n") + string.Join("\n", found)); return; }
            otherRepository = found[0];
            await Reset();
        }

        private Task Reset()
        {
            current = Present;
            path = new List<string>();
            return LoadRepository();
        }

        private async void OpenSelected()
        {
            var sel = Selected();
            if (sel.Count != 1) return;
            if (sel[0].IsDirectory) await Navigate(path.Concat(new[] { sel[0].Name }).ToList());
            else await OpenCopy(current.Time, sel[0]);
        }

        /// <summary>Abre uma cópia temporária, somente leitura, no programa padrão.</summary>
        private async Task OpenCopy(DateTime time, Entry e)
        {
            string target = Path.Combine(tempDir, Guid.NewGuid().ToString("N").Substring(0, 8), e.Name);
            var source = Repo;
            UseWaitCursor = true;
            try
            {
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    new Restorer(source, time, CancellationToken.None).WriteContent(e, target);
                    File.SetAttributes(target, FileAttributes.ReadOnly);
                });
                Shell(target);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException) { await Report(ex); }
            finally { UseWaitCursor = false; }
        }
        private void Shell(string file)
        {
            try { using (Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })) { } }
            catch (System.ComponentModel.Win32Exception ex) { if (ex.NativeErrorCode != 1223) ShowError(ex.Message); }
        }

        private void RestoreSelected(bool elsewhere)
        {
            var sel = Selected();
            if (sel.Count > 0) RestoreItems(current.Time, sel, elsewhere);
        }

        private async void RestoreItems(DateTime time, List<Entry> items, bool elsewhere)
        {
            if (restoring) return;
            var originals = items.Select(TargetOf).ToList(); // antes de esperar: a pasta aberta pode mudar
            var source = history;
            var at = path;
            restoring = UseWaitCursor = true;
            try
            {
                if (await WentOffline()) return;
                items = await Task.Run(() => items.Select(e => Resolve(source, at, e)).ToList());
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException) { await Report(e); return; }
            finally { restoring = UseWaitCursor = false; }            string folder = null;
            if (elsewhere)
            {
                var pick = FolderPicker.Show(this, L.T("Restaurar para", "Restore to"));
                if (pick.Length == 0) return;
                folder = pick[0];
            }
            RestoreDialog.Run(this, source.Repo, time, items.Select((e, i) => new KeyValuePair<Entry, string>(e,
                folder == null ? originals[i] : Path.Combine(folder, LeafName(e.Name)))).ToList());
        }

        /// <summary>Pastas monitoradas têm o caminho completo como nome; "D:\" vira "D".</summary>
        private static string LeafName(string name)
        {
            string leaf = Path.GetFileName(name.TrimEnd('\\'));
            return leaf.Length > 0 ? leaf : name.Substring(0, 1);
        }

        private async void ShowVersions()
        {
            var sel = Selected();
            if (sel.Count != 1 || sel[0].IsDirectory) return;
            using (var d = new VersionsDialog(history, path.Concat(new[] { sel[0].Name }).ToArray()))
            {
                var result = d.ShowDialog(this);
                if (result == DialogResult.Cancel) return;
                var time = d.Selected.TimeUtc.ToLocalTime();
                if (result == DialogResult.Yes) await OpenCopy(time, d.Selected.Entry);
                else RestoreItems(time, new List<Entry> { d.Selected.Entry }, result == DialogResult.Retry);
            }
        }

        private async void OpenSettings(bool firstRun)
        {
            using (var d = new SettingsForm(Config.Load(), firstRun))
            {
                var result = d.ShowDialog(this);
                if (result == DialogResult.Retry) { OpenRecovery(d.RecoverFrom); return; }
                if (result != DialogResult.OK) return;
            }
            nextMonitorCheck = DateTime.UtcNow.AddSeconds(5);
            monitoring = true;
            await LoadRepository();
        }

        private async void OpenRecovery(string folder)
        {
            using (var d = new RecoverForm(folder))
                if (d.ShowDialog(this) != DialogResult.OK) return;
            otherRepository = null;
            nextMonitorCheck = DateTime.UtcNow.AddSeconds(5);
            monitoring = true;
            await Reset();
        }

        private void ShowError(string message) => MessageBox.Show(this, message, AppPaths.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);

        // ---------------------------------------------------------------- andamento

        /// <summary>Uma vez por segundo. Nada aqui toca o destino, a menos que algo tenha mudado.</summary>
        private async Task Poll()
        {
            var state = AppPaths.Read(AppPaths.State);
            if (DateTime.UtcNow >= nextMonitorCheck)
            {
                nextMonitorCheck = DateTime.UtcNow.AddSeconds(5);
                monitoring = Watcher.IsRunning;
            }
            string verify = state.Get("verify");
            bool verifying = BackupRunner.IsRunning(Job.Verify), verified = wasVerifying && !verifying;
            wasVerifying = verifying;
            bool changed = state.Get("lastrun") != lastRun;
            lastRun = state.Get("lastrun");
            ShowState();

            if (changed) await LoadRepository();
            else if (offline && DateTime.UtcNow >= nextProbe)
            {
                nextProbe = DateTime.MaxValue; // uma tentativa por vez
                if (!await AllAway()) { nextProbe = DateTime.UtcNow.AddSeconds(30); await LoadRepository(); }
            }
            if (!verified || string.IsNullOrEmpty(verify)) return;
            AppPaths.UpdateState(s => s.Set("verify", ""));
            MessageBox.Show(this, verify, L.T("Verificar integridade", "Check integrity"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ShowState()
        {
            var state = AppPaths.Read(AppPaths.State);
            var config = Config.Load();
            string error = state.Get("error"), away = state.Get("away"), syncError = state.Get("syncerror");
            var last = BackupRunner.ParseTime(state.Get("lastchange"));
            string recent = last == DateTime.MinValue ? "" : L.T(" Última alteração: ", " Last change: ") + When(last.ToLocalTime()) + ".";
            Color color = Theme.Text;
            string text;

            Job? job = new[] { Job.Verify, Job.Scan, Job.Sync }.Where(j => File.Exists(AppPaths.Progress(j)) && (BackupRunner.IsRunning(j) || (j == Job.Scan && Watcher.IsRunning)))
                .Select(j => (Job?)j).FirstOrDefault();
            if (job != null)
            {
                var p = AppPaths.Read(AppPaths.Progress(job.Value));
                long done = p.GetLong("files"), expected = p.GetLong("expected");
                if (expected > 0) bar.Value = (int)Math.Min(100, done * 100 / expected);
                bar.Style = expected > 0 ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
                string size = Format.Size(p.GetLong("bytes"));
                text = job == Job.Sync ? L.T("Sincronizando… ", "Syncing… ") + size + L.T(" transferidos", " transferred")
                    : job == Job.Verify ? L.T("Verificando… ", "Checking… ") + done.ToString("N0") + L.T(" de ", " of ") + expected.ToString("N0") + L.T(" blocos", " blocks")
                    : (expected > 0 ? L.T("Conferindo as pastas… ", "Checking the folders… ") : L.T("Fazendo a primeira cópia… ", "Making the first copy… ")) + done.ToString("N0") + L.T(" arquivos, ", " files, ") + size;
            }
            else if (!config.IsComplete) text = L.T("Escolha as pastas e o destino em Configurações.", "Choose the folders and the destination in Settings.");
            else if (otherRepository != null) { text = offline ? L.T("Este backup está indisponível no momento.", "This backup is currently unavailable.") : L.T("Consultando outro backup (Mais > Voltar ao meu backup).", "Viewing another backup (More > Return to my backup)."); if (offline) color = Caution; }
            else if (!string.IsNullOrEmpty(error)) { text = error; color = Danger; }
            else if (!config.Automatic) { text = L.T("Monitoramento desligado nas Configurações: novas versões não estão sendo guardadas.", "Monitoring is off in Settings: new versions are not being saved."); color = Caution; }
            else if (!monitoring) { text = L.T("O monitoramento está parado. Abra o programa de novo para religar.", "Monitoring has stopped. Open the program again to turn it back on."); color = Danger; }
            else if (offline || state.GetLong("offline") == 1) { text = L.T("Destino indisponível no momento; as alterações serão guardadas quando ele voltar.", "Destination currently unavailable; changes will be saved when it is back.") + recent; color = Caution; }
            else if (config.HasPair && !string.IsNullOrEmpty(away))
            {
                text = (away == config.Network ? L.T("Pasta na rede indisponível; o histórico continua na pasta local", "Network folder unavailable; the history continues in the local folder") : L.T("Pasta local indisponível; o histórico está indo direto para a rede", "Local folder unavailable; the history is going directly to the network")) +
                    (pendingSync > 0 ? " (" + pendingSync.ToString("N0") + L.T(" a sincronizar)", " to sync)") : "") + "." + recent;
                color = Caution;
            }
            else if (config.HasPair && !string.IsNullOrEmpty(syncError)) { text = L.T("Falha ao sincronizar: ", "Could not sync: ") + syncError; color = Danger; }
            else if (state.SpaceWarning() is string warning) { text = warning; color = Caution; }
            else if (state.GetLong("startupblocked") == 1) { text = L.T("Monitorando, mas o Windows está impedindo o início automático. Ative o ", "Monitoring, but Windows is blocking automatic startup. Turn on ") + AppPaths.AppName + L.T(" em Configurações do Windows > Aplicativos > Inicialização.", " in Windows Settings > Apps > Startup."); color = Caution; }
            else
            {
                text = L.T("Monitorando.", "Monitoring.") + recent;
                if (state.GetLong("warnings") > 0) text += " " + state.GetLong("warnings") + L.T(" itens não puderam ser lidos (Mais > Ver registro).", " items could not be read (More > View log).");
            }
            bar.Visible = job != null;
            status.ForeColor = color;
            status.Text = text;
        }

        private static Color Danger => Theme.Dark ? Color.FromArgb(255, 153, 164) : Color.FromArgb(196, 43, 28);        private static Color Caution => Theme.Dark ? Color.FromArgb(255, 200, 87) : Color.FromArgb(157, 93, 0);

        private static string When(DateTime t) =>
            t.Date == DateTime.Today ? L.T("hoje, ", "today, ") + t.ToString("HH:mm") : t.Date == DateTime.Today.AddDays(-1) ? L.T("ontem, ", "yesterday, ") + t.ToString("HH:mm") : t.ToString("g");
    }
}
