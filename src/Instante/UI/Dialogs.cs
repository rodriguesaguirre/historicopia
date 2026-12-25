using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Instante.Core;

namespace Instante.UI
{
    /// <summary>Base das janelas de diálogo: fonte, escala e tema do sistema.</summary>
    internal class DialogBase : Form
    {
        protected DialogBase(string title)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            Padding = new Padding(12);
        }

        public static Button MakeButton(string text, EventHandler click = null, DialogResult result = DialogResult.None)
        {
            var b = new Button
            {
                Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 2, 8, 2),
                MinimumSize = new Size(88, 28), DialogResult = result, FlatStyle = FlatStyle.System, Margin = new Padding(0, 0, 6, 0)
            };
            if (click != null) b.Click += click;
            return b;
        }

        public static FlowLayoutPanel Row(params Control[] controls)
        {
            var p = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            p.Controls.AddRange(controls);
            return p;
        }
    }

    /// <summary>Limites do programa e a regra 3-2-1. É aceito uma vez, antes de tudo, e fica disponível em Mais > Sobre.</summary>
    internal sealed class NoticeDialog : DialogBase
    {
        // Se o texto mudar de sentido, aumente o número para pedir a concordância de novo.
        private const int Edition = 1;

        public static bool Accepted => AppPaths.Read(AppPaths.State).GetLong("notice") >= Edition;

        public NoticeDialog(bool ask) : base(ask ? L.T("Antes de começar", "Before you start") : L.T("Sobre o ", "About ") + AppPaths.AppName)
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            if (ask) StartPosition = FormStartPosition.CenterParent;
            var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Location = new Point(12, 12) };
            var version = typeof(NoticeDialog).Assembly.GetName().Version;
            if (!ask) Add(layout, AppPaths.AppName + " " + version.ToString(3), false, 0);
            Add(layout, L.T("Uso por sua conta e risco", "Use at your own risk"), true, ask ? 0 : 12);
            Add(layout, L.T("O ", "") + AppPaths.AppName + L.T(" é uma ferramenta gratuita para uso pessoal e não substitui um programa profissional de backup. ", " is a free tool for personal use and does not replace professional backup software. ") +
                L.T("Ele é fornecido no estado em que se encontra, sem garantia de nenhum tipo. Nos limites permitidos pela lei, o desenvolvedor ", "It is provided \"as is\", without warranty of any kind. To the extent permitted by law, the developer ") +
                L.T("não se responsabiliza por perda de dados nem por outros danos decorrentes do uso.", "is not liable for data loss or any other damages arising from its use."), false, 4);
            Add(layout, L.T("Aviso de segurança: siga a regra 3-2-1", "Safety notice: follow the 3-2-1 rule"), true, 14);
            Add(layout, L.T("3 cópias dos seus dados: a original e mais duas.\n2 tipos de mídia diferentes, por exemplo o disco do computador e um NAS ou disco externo.\n", "3 copies of your data: the original and two more.\n2 different types of media, such as the computer's disk and a NAS or external drive.\n") +
                L.T("1 cópia fora de casa ou do escritório, por exemplo na nuvem ou em um disco guardado em outro lugar.", "1 copy away from your home or office, such as in the cloud or on a drive kept elsewhere."), false, 4);
            Add(layout, L.T("Uma pasta de backup no mesmo disco dos arquivos não protege contra defeito, roubo ou vírus que sequestra arquivos. ", "A backup folder on the same disk as the files does not protect against disk failure, theft or ransomware. ") +
                L.T("De tempos em tempos, restaure alguns arquivos para confirmar que as cópias funcionam.", "From time to time, restore a few files to confirm that the copies work."), false, 10);

            var ok = MakeButton(ask ? L.T("&Li e concordo", "I have &read and agree") : "OK", (s, e) =>
            {
                if (ask) AppPaths.UpdateState(x => x.Set("notice", Edition));
                DialogResult = DialogResult.OK;
            });
            var row = Row(ok);
            if (ask) { var exit = MakeButton(L.T("&Sair", "E&xit"), null, DialogResult.Cancel); exit.Margin = new Padding(0); row.Controls.Add(exit); CancelButton = exit; }
            else CancelButton = ok;
            row.Anchor = AnchorStyles.Right;
            row.Margin = new Padding(0, 18, 0, 0);
            layout.Controls.Add(row);
            Controls.Add(layout);
            AcceptButton = ok;
            Theme.Apply(this);
            foreach (Control c in layout.Controls) if (c.Tag != null) c.Font = new Font(Font, FontStyle.Bold);
        }

        private static void Add(TableLayoutPanel layout, string text, bool title, int top) =>
            layout.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(480, 0), UseMnemonic = false, Margin = new Padding(0, top, 0, 0), Tag = title ? "título" : null });
    }

    /// <summary>Pergunta o que fazer quando já existe um arquivo diferente no lugar.</summary>
    internal sealed class ConflictDialog : DialogBase
    {
        private readonly CheckBox all = new CheckBox { Text = L.T("&Fazer o mesmo com os próximos conflitos", "&Do the same for the next conflicts"), AutoSize = true, Margin = new Padding(0, 12, 0, 12) };
        public ConflictChoice Choice { get; private set; } = ConflictChoice.Skip;
        public bool ForAll => all.Checked;
        public bool Aborted { get; private set; } = true;

        public ConflictDialog(string path, Entry old) : base(L.T("O arquivo já existe", "The file already exists"))
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var now = new FileInfo(FileSystem.Long(path));
            var text = new Label
            {
                AutoSize = true, MaximumSize = new Size(480, 0), Margin = new Padding(0), UseMnemonic = false,
                Text = path + "\n\n" +
                       L.T("Arquivo atual:\t", "Current file:\t") + now.LastWriteTime.ToString("g") + ", " + Format.Size(now.Length) + "\n" +
                       L.T("Do backup:\t", "From backup:\t") + old.Modified.ToString("g") + ", " + Format.Size(old.Size)
            };
            var keep = MakeButton(L.T("&Manter os dois", "&Keep both"), (s, e) => Pick(ConflictChoice.KeepBoth));
            var layout = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Location = new Point(12, 12) };
            layout.Controls.AddRange(new Control[]
            {
                text, all,
                Row(keep, MakeButton(L.T("&Substituir o atual", "&Replace the current one"), (s, e) => Pick(ConflictChoice.Overwrite)),
                    MakeButton(L.T("&Pular", "&Skip"), (s, e) => Pick(ConflictChoice.Skip)), MakeButton(L.T("Cancelar", "Cancel"), (s, e) => Close()))
            });
            Controls.Add(layout);
            AcceptButton = keep;
            Theme.Apply(this);
        }

        private void Pick(ConflictChoice c)
        {
            Choice = c;
            Aborted = false;
            Close();
        }
    }

    /// <summary>Executa uma restauração mostrando o andamento.</summary>
    internal sealed class RestoreDialog : DialogBase
    {
        private readonly Label file = new Label { AutoEllipsis = true, Bounds = new Rectangle(12, 12, 436, 20), UseMnemonic = false };
        private readonly ProgressBar bar = new ProgressBar { Bounds = new Rectangle(12, 38, 436, 18), Maximum = 1000 };
        private readonly CancellationTokenSource cancel = new CancellationTokenSource();
        private readonly Restorer restorer;
        private readonly List<KeyValuePair<Entry, string>> items;
        private readonly long total;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private ConflictChoice? forAll;
        private long done, nextUpdate;
        private bool finished, failed;

        private RestoreDialog(string title, Repository repo, DateTime time, List<KeyValuePair<Entry, string>> items) : base(title)
        {
            this.items = items;
            total = Math.Max(1, items.Sum(i => i.Key.Size));
            restorer = new Restorer(repo, time, cancel.Token) { OnConflict = Ask, OnProgress = Update };
            ClientSize = new Size(460, 104);
            var stop = MakeButton(L.T("Cancelar", "Cancel"), (s, e) => cancel.Cancel());
            stop.Location = new Point(360, 66);
            Controls.AddRange(new Control[] { file, bar, stop });
            CancelButton = stop;
            Theme.Apply(this);
        }

        /// <summary>Restaura cada item no caminho indicado e mostra o resultado.</summary>
        public static void Run(IWin32Window owner, Repository repo, DateTime time, List<KeyValuePair<Entry, string>> items)
        {
            var r = Execute(owner, L.T("Restaurando", "Restoring"), repo, time, items, out bool completed);
            string text = r.Restored == 1 ? L.T("1 arquivo restaurado.", "1 file restored.") : r.Restored + L.T(" arquivos restaurados.", " files restored.");
            if (!completed) text = L.T("Restauração interrompida. ", "Restore interrupted. ") + text;
            if (r.AlreadyEqual > 0) text += "\n" + r.AlreadyEqual + L.T(" já estavam iguais ao backup.", " already matched the backup.");
            if (r.Skipped > 0) text += "\n" + r.Skipped + L.T(" pulados.", " skipped.");
            if (r.Errors.Count > 0) text += "\n\n" + r.Errors.Count + L.T(" com erro:\n", " with errors:\n") + string.Join("\n", r.Errors.Take(8));
            foreach (var e in r.Errors) Log.Write(L.T("Restauração: ", "Restore: ") + e);
            MessageBox.Show(owner, text, L.T("Restaurar", "Restore"), MessageBoxButtons.OK, r.Errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }

        /// <summary>Restaura e devolve o que aconteceu. "completed" diz se todos os itens foram tentados.</summary>
        public static Restorer Execute(IWin32Window owner, string title, Repository repo, DateTime time, List<KeyValuePair<Entry, string>> items, out bool completed)
        {
            using (var d = new RestoreDialog(title, repo, time, items))
            {
                d.ShowDialog(owner);
                completed = !d.failed;
                return d.restorer;
            }
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                await Task.Run(() =>
                {
                    FileSystem.KeepAwake(true);
                    try { foreach (var i in items) restorer.Restore(i.Key, i.Value); }
                    finally { FileSystem.KeepAwake(false); }
                });
            }
            catch (OperationCanceledException) { failed = true; }
            catch (Exception ex) { failed = true; restorer.Errors.Add(ex.Message); }
            finished = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!finished) { cancel.Cancel(); e.Cancel = true; }
            base.OnFormClosing(e);
        }

        private ConflictChoice Ask(string path, Entry entry)
        {
            // O Windows já criou o dele, que só guarda a aparência da pasta.
            if (Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return ConflictChoice.Skip;
            if (forAll.HasValue) return forAll.Value;
            return (ConflictChoice)Invoke(new Func<ConflictChoice>(() =>
            {
                using (var d = new ConflictDialog(path, entry))
                {
                    d.ShowDialog(this);
                    if (d.Aborted) cancel.Cancel();
                    else if (d.ForAll) forAll = d.Choice;
                    return d.Choice;
                }
            }));
        }

        private void Update(string path, long bytes)
        {
            done += bytes;
            if (clock.ElapsedMilliseconds < nextUpdate) return;
            nextUpdate = clock.ElapsedMilliseconds + 100;
            int value = (int)Math.Min(1000, done * 1000.0 / total);
            BeginInvoke(new Action(() => { bar.Value = value; file.Text = path; }));
        }
    }

    /// <summary>Todas as versões diferentes de um mesmo arquivo ao longo da linha do tempo.</summary>
    internal sealed class VersionsDialog : DialogBase
    {
        private readonly FileListView list = new FileListView { Bounds = new Rectangle(12, 12, 516, 240), MultiSelect = false };
        private readonly History history;
        private readonly string[] path;
        private readonly Button[] actions;
        private bool closed;

        public FileVersion Selected { get; private set; }

        /// <summary>O que o usuário pediu: Yes = abrir, OK = restaurar, Retry = restaurar em outra pasta.</summary>
        public VersionsDialog(History history, string[] path) : base(L.T("Versões de ", "Versions of ") + path.Last())
        {
            this.history = history;
            this.path = path;
            ClientSize = new Size(540, 304);
            list.Columns.Add(L.T("Modificado em", "Modified"), 170);
            list.Columns.Add(L.T("Tamanho", "Size"), 90, HorizontalAlignment.Right);
            list.Columns.Add(L.T("Guardado em", "Saved"), 230);
            actions = new[]
            {
                MakeButton(L.T("&Restaurar", "&Restore"), (s, e) => Finish(DialogResult.OK)),
                MakeButton(L.T("Restaurar &para…", "Restore &to…"), (s, e) => Finish(DialogResult.Retry)),
                MakeButton(L.T("&Abrir", "&Open"), (s, e) => Finish(DialogResult.Yes))
            };
            var close = MakeButton(L.T("Fechar", "Close"), null, DialogResult.Cancel);
            var row = Row(actions.Concat(new[] { close }).ToArray());
            row.Location = new Point(12, 264);
            foreach (var a in actions) a.Enabled = false;
            list.SelectedIndexChanged += (s, e) => { foreach (var a in actions) a.Enabled = list.SelectedIndices.Count > 0; };
            list.DoubleClick += (s, e) => Finish(DialogResult.Yes);
            Controls.AddRange(new Control[] { list, row });
            CancelButton = close;
            Theme.Apply(this);
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            UseWaitCursor = true;
            try
            {
                var versions = await Task.Run(() => history.Versions(path));
                if (closed) return;
                list.Items.AddRange(versions.Select(v => new ListViewItem(
                    new[] { v.Entry.Modified.ToString("G"), Format.Size(v.Entry.Size), v.TimeUtc.ToLocalTime().ToString("G") }, ShellIcons.Get(v.Entry.Name, false).Key) { Tag = v }).ToArray());
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (!closed) UseWaitCursor = false;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closed = true;
            base.OnFormClosed(e);
        }

        private void Finish(DialogResult result)
        {
            if (list.SelectedItems.Count == 0) return;
            Selected = (FileVersion)list.SelectedItems[0].Tag;
            DialogResult = result;
        }
    }
}
