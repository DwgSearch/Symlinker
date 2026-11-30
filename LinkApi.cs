namespace Symlinker
{
    using System;
    using System.ComponentModel;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Text;
    using Microsoft.Win32.SafeHandles;

    /// <summary>
    /// The three operations the .NET Framework has no managed API for: creating a symbolic link, creating a hard link
    /// and reading where a link points. Failures are reported as <see cref="Win32Exception"/> with the Windows error code.
    /// </summary>
    internal interface ILinkApi
    {
        void CreateSymbolicLink(string linkPath, string targetPath, bool targetIsDirectory);

        void CreateHardLink(string linkPath, string existingFile);

        /// <summary>The stored target of a symbolic link or junction (relative targets are returned as stored), or null.</summary>
        string GetLinkTarget(string path);
    }

    internal static class LinkApi
    {
        /// <summary>Replaced by the tests on Linux; on Windows it is always the real implementation.</summary>
        internal static ILinkApi Current { get; set; } = new Win32LinkApi();
    }

    /// <summary>Reads the target out of a raw REPARSE_DATA_BUFFER (the result of FSCTL_GET_REPARSE_POINT).</summary>
    internal static class ReparseParser
    {
        internal const uint TagSymlink = 0xA000000C;
        internal const uint TagMountPoint = 0xA0000003;

        public static bool TryGetTarget(byte[] data, int length, out string target)
        {
            target = null;
            if (data == null || length < 16 || length > data.Length)
            {
                return false;
            }

            var tag = BitConverter.ToUInt32(data, 0);
            int pathBufferStart;
            if (tag == TagSymlink)
            {
                pathBufferStart = 8 + 12; // header + 4 x ushort + flags
            }
            else if (tag == TagMountPoint)
            {
                pathBufferStart = 8 + 8; // header + 4 x ushort
            }
            else
            {
                return false;
            }

            var substituteOffset = BitConverter.ToUInt16(data, 8);
            var substituteLength = BitConverter.ToUInt16(data, 10);
            var printOffset = BitConverter.ToUInt16(data, 12);
            var printLength = BitConverter.ToUInt16(data, 14);

            string text = null;
            if (substituteLength > 0 && pathBufferStart + substituteOffset + substituteLength <= length)
            {
                text = Encoding.Unicode.GetString(data, pathBufferStart + substituteOffset, substituteLength);
            }
            else if (printLength > 0 && pathBufferStart + printOffset + printLength <= length)
            {
                text = Encoding.Unicode.GetString(data, pathBufferStart + printOffset, printLength);
            }

            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            // NT paths: \??\C:\x -> C:\x and \??\UNC\server\share -> \\server\share.
            if (text.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                text = @"\\" + text.Substring(8);
            }
            else if (text.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                text = text.Substring(4);
            }

            // A relative symbolic link keeps its relative target (the caller resolves it); the rest is absolute.
            target = text;
            return true;
        }
    }

    /// <summary>The real Windows implementation (kernel32).</summary>
    internal sealed class Win32LinkApi : ILinkApi
    {
        private const uint SymbolicLinkFlagDirectory = 0x1;
        private const uint SymbolicLinkFlagAllowUnprivilegedCreate = 0x2; // Windows 10 1703+ with Developer Mode
        private const int ErrorInvalidParameter = 87;

        private const uint FileShareAll = 0x7;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FsctlGetReparsePoint = 0x000900A8;
        private const int ReparseBufferSize = 16 * 1024;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateSymbolicLinkW")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool CreateSymbolicLinkNative(string symlinkFileName, string targetFileName, uint flags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkNative(string fileName, string existingFileName, IntPtr securityAttributes);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFileNative(
            string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
            uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle device, uint controlCode, IntPtr inBuffer, uint inBufferSize,
            byte[] outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

        public void CreateSymbolicLink(string linkPath, string targetPath, bool targetIsDirectory)
        {
            var flags = targetIsDirectory ? SymbolicLinkFlagDirectory : 0u;

            // Without administrator rights this only works on Windows 10 1703+ with Developer Mode on.
            // Older systems reject the "unprivileged" flag as an invalid parameter, so ask again without it.
            if (CreateSymbolicLinkNative(linkPath, targetPath, flags | SymbolicLinkFlagAllowUnprivilegedCreate))
            {
                return;
            }

            var error = Marshal.GetLastWin32Error();
            if (error == ErrorInvalidParameter)
            {
                if (CreateSymbolicLinkNative(linkPath, targetPath, flags))
                {
                    return;
                }

                error = Marshal.GetLastWin32Error();
            }

            throw new Win32Exception(error);
        }

        public void CreateHardLink(string linkPath, string existingFile)
        {
            if (!CreateHardLinkNative(linkPath, existingFile, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        public string GetLinkTarget(string path)
        {
            using (var handle = CreateFileNative(
                path, 0, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    return null;
                }

                var buffer = new byte[ReparseBufferSize];
                if (!DeviceIoControl(handle, FsctlGetReparsePoint, IntPtr.Zero, 0, buffer, (uint)buffer.Length, out var returned, IntPtr.Zero))
                {
                    return null;
                }

                return ReparseParser.TryGetTarget(buffer, (int)returned, out var target) ? target : null;
            }
        }
    }
}
