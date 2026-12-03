using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NyangTalk.Adapters.GameLink
{
    /// <summary>Conservative mutation boundary: no reparse points, including roots, ancestors and file leaves.</summary>
    public static class PathBoundary
    {
        public static void Check(string root, string path)
        {
            var basis = Path.GetFullPath(root).TrimEnd('\\');
            var full = Path.GetFullPath(path).TrimEnd('\\');
            if (!string.Equals(basis, full, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(basis + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("path outside approved folder: " + path);
            if (full.Substring(Math.Min(2, full.Length)).IndexOf(':') >= 0) throw new InvalidDataException("alternate file stream refused");
            for (var p = full; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(p); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("linked path refused: " + p);
            }
        }

        /// <summary>Hold directory handles without delete sharing until an operation ends, preventing ancestor swaps.</summary>
        public sealed class Lease : IDisposable
        {
            private readonly Dictionary<string, SafeFileHandle> _handles = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
            public void Protect(string root, string path)
            {
                Check(root, path);
                for (var p = Path.GetFullPath(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                {
                    if (!Directory.Exists(p) || _handles.ContainsKey(p)) continue;
                    // Metadata-only handles do not participate in delete sharing checks on Windows.
                    var handle = OpenDirectory(p, 1, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    if (handle.IsInvalid) { int error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new IOException("cannot protect directory: " + p, new Win32Exception(error)); }
                    FileInformation info;
                    if (!GetFileInformationByHandle(handle, out info) || (info.Attributes & 0x400) != 0)
                    { handle.Dispose(); throw new InvalidDataException("linked or unavailable directory: " + p); }
                    _handles.Add(p, handle);
                }
                Check(root, path);
            }
            public void Dispose() { foreach (var h in _handles.Values) h.Dispose(); _handles.Clear(); }
            public void ReleaseBelow(string root)
            {
                var prefix = Path.GetFullPath(root).TrimEnd('\\') + "\\";
                var keys = new List<string>();
                foreach (var p in _handles.Keys) if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) keys.Add(p);
                foreach (var p in keys) { _handles[p].Dispose(); _handles.Remove(p); }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    }
}
