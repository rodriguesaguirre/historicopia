using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Instante.Core
{
    /// <summary>Item encontrado ao listar uma pasta.</summary>
    internal struct FoundItem
    {
        public string Name;
        public FileAttributes Attributes;
        public long Size;
        public long ModifiedUtc; // FILETIME

        public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
    }

    /// <summary>Acesso ao sistema de arquivos com caminhos longos e sem seguir links.</summary>
    internal static class FileSystem
    {
        private const uint TagSymlink = 0xA000000C;
        private const uint TagMountPoint = 0xA0000003;
        private const int AttrOffline = 0x1000;
        private const int AttrRecallOnOpen = 0x40000;
        private const int AttrRecallOnDataAccess = 0x400000;

        /// <summary>Prefixo que libera caminhos com mais de 260 caracteres.</summary>
        public static string Long(string path)
        {
            if (path.StartsWith(@"\\?\")) return path;
            if (path.StartsWith(@"\\")) return @"\\?\UNC\" + path.Substring(2);
            return @"\\?\" + path;
        }

        /// <summary>Arquivo que só existe na nuvem (OneDrive etc.): ler forçaria o download.</summary>
        public static bool IsCloudOnly(FileAttributes a) =>
            ((int)a & (AttrOffline | AttrRecallOnOpen | AttrRecallOnDataAccess)) != 0;

        public static bool IsNetworkPath(string path)
        {
            if (path.StartsWith(@"\\")) return true;
            try { return new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network; }
            catch (ArgumentException) { return false; }
        }

        /// <summary>Faz o Windows mostrar os atributos reais dos arquivos sob demanda da nuvem.</summary>
        public static void ExposeCloudPlaceholders()
        {
            try { RtlSetProcessPlaceholderCompatibilityMode(2); }
            catch (EntryPointNotFoundException) { }
        }

        /// <summary>Lista uma pasta. Links simbólicos e junções são ignorados para evitar ciclos.</summary>
        public static List<FoundItem> List(string directory)
        {
            var result = new List<FoundItem>();
            string pattern = Long(directory).TrimEnd('\\') + @"\*";
            using (var h = FindFirstFileEx(pattern, 1, out var d, 0, IntPtr.Zero, 2))
            {
                if (h.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 2) return result; // raiz de unidade vazia
                    throw new IOException(new Win32Exception(err).Message, unchecked((int)0x80070000) | err);
                }
                do
                {
                    if (d.cFileName == "." || d.cFileName == "..") continue;
                    if (Convert(d) is FoundItem item) result.Add(item);
                } while (FindNextFile(h, out d));

                int last = Marshal.GetLastWin32Error();
                if (last != 18) // ERROR_NO_MORE_FILES: qualquer outro código é uma listagem incompleta
                    throw new IOException(new Win32Exception(last).Message, unchecked((int)0x80070000) | last);
            }
            return result;
        }

        private static FoundItem? Convert(WIN32_FIND_DATA d)
        {
            var attrs = (FileAttributes)d.dwFileAttributes;
            if ((attrs & FileAttributes.ReparsePoint) != 0 && (d.dwReserved0 == TagSymlink || d.dwReserved0 == TagMountPoint)) return null;
            return new FoundItem
            {
                Name = d.cFileName,
                Attributes = attrs,
                Size = ((long)d.nFileSizeHigh << 32) | d.nFileSizeLow,
                ModifiedUtc = ((long)d.ftLastWriteTime.dwHighDateTime << 32) | (uint)d.ftLastWriteTime.dwLowDateTime
            };
        }

        /// <summary>Um item pelo caminho completo. Null se não existir ou se for um link.</summary>
        public static FoundItem? Stat(string path)
        {
            using (var h = FindFirstFileEx(Long(path), 1, out var d, 0, IntPtr.Zero, 0))
            {
                if (!h.IsInvalid) return Convert(d);
                int err = Marshal.GetLastWin32Error();
                if (err == 2 || err == 3) return null;
                throw new IOException(new Win32Exception(err).Message, unchecked((int)0x80070000) | err);
            }
        }

        public static FileStream OpenForBackup(string path) =>
            new FileStream(Long(path), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);

        /// <summary>Reduz a prioridade de CPU, disco e memória da thread atual.</summary>
        public static void EnterBackgroundMode() => SetThreadPriority(GetCurrentThread(), 0x10000);
        public static void LeaveBackgroundMode() => SetThreadPriority(GetCurrentThread(), 0x20000);

        /// <summary>Impede (ou volta a permitir) que o computador durma enquanto a thread atual trabalha.</summary>
        public static void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000001 : 0x80000000);

        /// <summary>Devolve ao Windows a memória que o processo não está usando.</summary>
        public static void TrimMemory()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            SetProcessWorkingSetSize(new IntPtr(-1), new IntPtr(-1), new IntPtr(-1));
        }

        /// <summary>Grava em um arquivo temporário e só então assume o nome final.</summary>
        public static void WriteAtomic(string path, byte[] content)
        {
            string tmp = path + ".tmp";
            using (var fs = new FileStream(Long(tmp), FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(content, 0, content.Length);
                fs.Flush(true);
            }
            MoveReplace(tmp, path);
        }

        public static void MoveReplace(string from, string to)
        {
            if (!MoveFileEx(Long(from), Long(to), 1 | 8)) // REPLACE_EXISTING | WRITE_THROUGH
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException(new Win32Exception(err).Message, unchecked((int)0x80070000) | err);
            }
        }

        public static bool TryDelete(string path)
        {
            try { File.Delete(Long(path)); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATA
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        private sealed class SafeFindHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private SafeFindHandle() : base(true) { }
            protected override bool ReleaseHandle() => FindClose(handle);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFindHandle FindFirstFileEx(string name, int infoLevel, out WIN32_FIND_DATA data,
            int searchOp, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextFile(SafeFindHandle h, out WIN32_FIND_DATA data);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string from, string to, int flags);
        [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetThreadPriority(IntPtr thread, int priority);
        [DllImport("ntdll.dll")] private static extern sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);
    }
}
