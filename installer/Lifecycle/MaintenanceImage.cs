using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal sealed class MaintenanceImage : IDisposable
{
    internal const string Name = "opssh-install-maintenance.exe";
    private readonly List<SafeFileHandle> directories = new List<SafeFileHandle>();
    private FileStream image;
    internal string PathName { get; private set; }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint characters, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { internal uint Attributes; internal uint Tag; }
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out AttributeTag value, uint size);

    private static bool Ordinary(SafeFileHandle file)
    {
        AttributeTag tag;
        return !file.IsInvalid && GetFileInformationByHandleEx(file, 9, out tag, 8) && (tag.Attributes & 0x400) == 0;
    }

    private static string Final(SafeFileHandle handle)
    {
        var path = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 1);
        if (length == 0 || length >= path.Capacity) throw new IOException("Cannot resolve the maintenance resource.");
        return path.ToString();
    }

    internal static string InstallationId(string directory)
    {
        using (var handle = CreateFile(directory, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero))
        {
            if (!Ordinary(handle))
                throw new IOException("The registered installation directory is unavailable.");
            string volumePath = Final(handle);
            if (!volumePath.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The registered installation is not on a local volume.");
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(volumePath))).Replace("-", "").ToLowerInvariant();
        }
    }

    internal static string BundledPath
    {
        get { return Path.Combine(Path.GetDirectoryName(typeof(MaintenanceImage).Assembly.Location), Name); }
    }

    internal static MaintenanceImage Open(string source)
    {
        var pin = new MaintenanceImage();
        try
        {
            string canonical;
            using (var original = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                canonical = Final(original.SafeFileHandle);
            int boundary = canonical.IndexOf("}\\", StringComparison.Ordinal);
            if (!canonical.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || boundary < 0 ||
                !String.Equals(Path.GetFileName(canonical), Name, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Unexpected maintenance image.");
            string directory = canonical.Substring(0, boundary + 2);
            string[] parts = canonical.Substring(boundary + 2).Split('\\');
            for (int i = 0; i < parts.Length - 1; i++)
            {
                directory = directory.TrimEnd('\\') + "\\" + parts[i];
                var handle = CreateFile(directory, 0x80, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                pin.directories.Add(handle);
                if (!Ordinary(handle) || !String.Equals(Final(handle), directory, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Cannot hold the maintenance resource directory.");
            }
            var executable = CreateFile(canonical, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (!Ordinary(executable)) { executable.Dispose(); throw new IOException("Cannot pin the maintenance image."); }
            pin.image = new FileStream(executable, FileAccess.Read);
            if (pin.image.Length < 1 || pin.image.Length > 32 * 1024 * 1024 ||
                !String.Equals(Final(pin.image.SafeFileHandle), canonical, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Invalid maintenance resource.");
            using (var hash = SHA256.Create())
            using (var expected = Assembly.GetExecutingAssembly().GetManifestResourceStream("opssh.maintenance.sha256"))
            {
                byte[] actual = hash.ComputeHash(pin.image);
                int difference = expected == null || expected.Length != actual.Length ? 1 : 0;
                if (difference == 0)
                    foreach (byte item in actual) difference |= expected.ReadByte() ^ item;
                if (difference != 0) throw new InvalidDataException("The maintenance image differs from the MSI build.");
            }
            pin.PathName = canonical;
            return pin;
        }
        catch { pin.Dispose(); throw; }
    }

    // All arguments are validated verb, GUID, SID, hash or numeric tokens. No paths or shell commands.
    internal Process Start(string arguments, bool requestElevation)
    {
        var start = new ProcessStartInfo(PathName, arguments);
        start.UseShellExecute = requestElevation;
        start.CreateNoWindow = !requestElevation;
        start.WorkingDirectory = Environment.SystemDirectory;
        if (requestElevation) { start.Verb = "runas"; start.WindowStyle = ProcessWindowStyle.Hidden; }
        return Process.Start(start);
    }

    internal int Run(string arguments, int timeout)
    {
        using (var child = Start(arguments, false))
        {
            if (child.WaitForExit(timeout)) return child.ExitCode;
            try { child.Kill(); child.WaitForExit(3000); }
            catch (InvalidOperationException) { }
            return 13;
        }
    }

    internal void CopyTo(string destination)
    {
        image.Position = 0;
        using (var copy = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            image.CopyTo(copy);
            copy.Flush(true);
        }
    }

    public void Dispose()
    {
        if (image != null) image.Dispose();
        for (int i = directories.Count - 1; i >= 0; i--) directories[i].Dispose();
    }
}
