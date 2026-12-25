using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Instante.UI
{
    /// <summary>Acompanha o modo claro/escuro do Windows usando os temas dos próprios controles nativos.</summary>
    internal static class Theme
    {
        public static bool Dark { get; private set; }
        public static Color Back => Dark ? Color.FromArgb(32, 32, 32) : SystemColors.Control;
        public static Color Field => Dark ? Color.FromArgb(25, 25, 25) : SystemColors.Window;
        public static Color Text => Dark ? Color.FromArgb(240, 240, 240) : SystemColors.ControlText;
        public static Color Muted => Dark ? Color.FromArgb(165, 165, 165) : SystemColors.GrayText;

        public static void Initialize()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                Dark = !SystemInformation.HighContrast && k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            // Ordinais presentes desde o Windows 10 1903; antes disso o programa fica claro.
            if (Dark && Environment.OSVersion.Version.Build < 18362) Dark = false;
            if (!Dark) return;
            try { SetPreferredAppMode(1); FlushMenuThemes(); }
            catch (EntryPointNotFoundException) { Dark = false; }
        }

        /// <summary>Aplica o tema à janela e a tudo dentro dela.</summary>
        public static void Apply(Form form)
        {
            form.Font = SystemFonts.MessageBoxFont;
            form.BackColor = Back;
            form.ForeColor = Text;
            OnHandle(form, () => { int on = Dark ? 1 : 0; DwmSetWindowAttribute(form.Handle, 20, ref on, 4); });
            ApplyTo(form);
        }

        private static void ApplyTo(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (c is ListView || c is TreeView || c is ListBox)
                {
                    c.BackColor = Field; c.ForeColor = Text;
                    OnHandle(c, () => SetWindowTheme(c.Handle, Dark ? "DarkMode_Explorer" : "Explorer", null));
                }
                else if (c is TextBoxBase || c is UpDownBase || c is ComboBox)
                {
                    c.BackColor = Field; c.ForeColor = Text;
                    if (Dark) OnHandle(c, () => SetWindowTheme(c.Handle, "DarkMode_CFD", null));
                }
                else if (c is Button b)
                {
                    b.FlatStyle = FlatStyle.System;
                    if (Dark) OnHandle(c, () => SetWindowTheme(c.Handle, "DarkMode_Explorer", null));
                }
                if (!(c is UpDownBase)) ApplyTo(c);
                else if (Dark) foreach (Control inner in c.Controls) OnHandle(inner, () => SetWindowTheme(inner.Handle, "DarkMode_Explorer", null));
            }
        }

        private static void OnHandle(Control c, Action a)
        {
            if (c.IsHandleCreated) a();
            c.HandleCreated += (s, e) => a();
        }

        [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);
        [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] public static extern int SetWindowTheme(IntPtr h, string app, string ids);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
    }

    /// <summary>ListView nativo com ícones do Explorador e cabeçalho legível no modo escuro.</summary>
    internal sealed class FileListView : ListView
    {
        private const int WmNotify = 0x4E, NmCustomDraw = -12;

        public FileListView()
        {
            View = View.Details;
            FullRowSelect = true;
            HideSelection = false;
            DoubleBuffered = true;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.Style |= 0x40; // LVS_SHAREIMAGELISTS: a lista de ícones é do sistema
                return p;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SendMessage(Handle, 0x1003, (IntPtr)1, ShellIcons.ImageList); // LVM_SETIMAGELIST
            if (Theme.Dark) Theme.SetWindowTheme(SendMessage(Handle, 0x101F, IntPtr.Zero, IntPtr.Zero), "DarkMode_ItemsView", null);
        }

        protected override void WndProc(ref Message m)
        {
            if (Theme.Dark && m.Msg == WmNotify)
            {
                var d = (NMCUSTOMDRAW)Marshal.PtrToStructure(m.LParam, typeof(NMCUSTOMDRAW));
                if (d.hdr.code == NmCustomDraw)
                {
                    if (d.drawStage == 1) { m.Result = (IntPtr)0x20; return; }
                    if (d.drawStage == 0x10001) { SetTextColor(d.hdc, ColorTranslator.ToWin32(Theme.Text)); m.Result = IntPtr.Zero; return; }
                }
            }
            base.WndProc(ref m);
        }

        /// <summary>Mostra a seta de ordenação nativa.</summary>
        public void SetSortArrow(int column, bool ascending)
        {
            IntPtr header = SendMessage(Handle, 0x101F, IntPtr.Zero, IntPtr.Zero);
            for (int i = 0; i < Columns.Count; i++)
            {
                var item = new HDITEM { mask = 4 };
                SendMessage(header, 0x120B, (IntPtr)i, ref item);
                item.fmt &= ~0x600;
                if (i == column) item.fmt |= ascending ? 0x400 : 0x200;
                SendMessage(header, 0x120C, (IntPtr)i, ref item);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NMHDR { public IntPtr hwndFrom, idFrom; public int code; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NMCUSTOMDRAW
        {
            public NMHDR hdr;
            public int drawStage;
            public IntPtr hdc;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HDITEM
        {
            public int mask, cxy;
            public IntPtr pszText, hbm;
            public int cchTextMax, fmt;
            public IntPtr lParam;
            public int iImage, iOrder, type;
            public IntPtr pvFilter;
            public int state;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, ref HDITEM l);
        [DllImport("gdi32.dll")] private static extern int SetTextColor(IntPtr hdc, int color);
    }

    /// <summary>Ícones e descrições de tipo do Explorador, pela extensão (não toca no arquivo).</summary>
    internal static class ShellIcons
    {
        private static readonly Dictionary<string, KeyValuePair<int, string>> Cache =
            new Dictionary<string, KeyValuePair<int, string>>(StringComparer.OrdinalIgnoreCase);
        public static readonly IntPtr ImageList = Query("x", false, out _);

        public static KeyValuePair<int, string> Get(string name, bool directory)
        {
            string ext;
            try { ext = directory ? "\\" : Path.GetExtension(name); }
            catch (ArgumentException) { ext = ""; }
            if (!Cache.TryGetValue(ext, out var r))
            {
                Query(directory ? "pasta" : "x" + ext, directory, out var info);
                Cache[ext] = r = new KeyValuePair<int, string>(info.iIcon, info.szTypeName);
            }
            return r;
        }

        private static IntPtr Query(string name, bool directory, out SHFILEINFO info) =>
            SHGetFileInfo(name, directory ? 0x10 : 0x80, out info, Marshal.SizeOf(typeof(SHFILEINFO)), 0x4000 | 0x400 | 0x10 | 0x1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string path, int attributes, out SHFILEINFO info, int size, int flags);
    }

    /// <summary>Seletor de pastas moderno do Windows (o do .NET Framework ainda é o antigo).</summary>
    internal static class FolderPicker
    {
        public static string[] Show(IWin32Window owner, string title, bool multiple = false, string initial = null)
        {
            var dialog = (IFileOpenDialog)new FileOpenDialogClass();
            try
            {
                dialog.GetOptions(out uint options);
                dialog.SetOptions(options | 0x20 | 0x40 | (multiple ? 0x200u : 0)); // pastas, só sistema de arquivos
                dialog.SetTitle(title);
                if (!string.IsNullOrEmpty(initial) && !Core.FileSystem.IsNetworkPath(initial) && Directory.Exists(initial) &&
                    SHCreateItemFromParsingName(initial, IntPtr.Zero, typeof(IShellItem).GUID, out var item) == 0) dialog.SetFolder(item);
                int hr = dialog.Show(owner.Handle);
                if (hr == unchecked((int)0x800704C7)) return new string[0]; // cancelado
                Marshal.ThrowExceptionForHR(hr);
                dialog.GetResults(out var results);
                results.GetCount(out uint n);
                var paths = new string[n];
                for (uint i = 0; i < n; i++)
                {
                    results.GetItemAt(i, out var r);
                    r.GetDisplayName(0x80058000, out paths[i]);
                }
                return paths;
            }
            finally { Marshal.FinalReleaseComObject(dialog); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr bind, [MarshalAs(UnmanagedType.LPStruct)] Guid iid, out IShellItem item);

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] private class FileOpenDialogClass { }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr a, ref Guid b, ref Guid c, out IntPtr d);
            void GetParent(out IShellItem p);
            void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint mask, out uint a);
            void Compare(IShellItem o, uint hint, out int order);
        }

        [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemArray
        {
            void BindToHandler(IntPtr a, ref Guid b, ref Guid c, out IntPtr d);
            void GetPropertyStore(int f, ref Guid r, out IntPtr p);
            void GetPropertyDescriptionList(IntPtr k, ref Guid r, out IntPtr p);
            void GetAttributes(int f, uint mask, out uint a);
            void GetCount(out uint n);
            void GetItemAt(uint i, out IShellItem item);
        }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(uint n, IntPtr f);
            void SetFileTypeIndex(uint i);
            void GetFileTypeIndex(out uint i);
            void Advise(IntPtr e, out uint c);
            void Unadvise(uint c);
            void SetOptions(uint o);
            void GetOptions(out uint o);
            void SetDefaultFolder(IShellItem i);
            void SetFolder(IShellItem i);
            void GetFolder(out IShellItem i);
            void GetCurrentSelection(out IShellItem i);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string n);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string n);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string t);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string t);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string t);
            void GetResult(out IShellItem i);
            void AddPlace(IShellItem i, int p);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string e);
            void Close(int hr);
            void SetClientGuid(ref Guid g);
            void ClearClientData();
            void SetFilter(IntPtr f);
            void GetResults(out IShellItemArray a);
            void GetSelectedItems(out IShellItemArray a);
        }
    }

    internal static class NetworkShare
    {
        /// <summary>Conecta a uma pasta de rede; se ela exigir senha, o próprio Windows pergunta e guarda.</summary>
        public static void Connect(IntPtr owner, string path)
        {
            var parts = path.TrimStart('\\').Split('\\');
            if (!path.StartsWith(@"\\") || parts.Length < 2) return;
            var r = new NETRESOURCE { dwType = 1, lpRemoteName = @"\\" + parts[0] + @"\" + parts[1] };
            int err = WNetAddConnection3(owner, ref r, null, null, 0x8 | 0x1); // INTERACTIVE | UPDATE_PROFILE
            if (err != 0 && err != 1219) throw new IOException(new Win32Exception(err).Message);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NETRESOURCE
        {
            public int dwScope, dwType, dwDisplayType, dwUsage;
            public string lpLocalName, lpRemoteName, lpComment, lpProvider;
        }

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetAddConnection3(IntPtr owner, ref NETRESOURCE r, string password, string user, int flags);
    }
}
