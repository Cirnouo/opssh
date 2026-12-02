using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Opssh.Installation
{
    internal static class InstalledProcesses
    {
        private const uint Limited = 0x00101000;

        private static string Image(SafeProcessHandle process)
        {
            var path = new StringBuilder(32768);
            int count = path.Capacity;
            if (!QueryFullProcessImageName(process, 0, path, ref count)) throw new Win32Exception();
            return path.ToString();
        }

        internal static bool WasRunning(string root, string originalSid)
        {
            string flat = Path.Combine(root, "opssh-tray.exe");
            string runtime = Path.Combine(root, "opssh-runtime", "opssh-tray.exe");
            using (var viewer = Process.GetCurrentProcess())
            foreach (var candidate in Process.GetProcessesByName("opssh-tray"))
            using (candidate)
            using (var h = OpenProcess(Limited, false, candidate.Id))
            {
                if (h.IsInvalid) continue;
                string image = Image(h);
                if ((!String.Equals(image, flat, StringComparison.OrdinalIgnoreCase) && !String.Equals(image, runtime, StringComparison.OrdinalIgnoreCase)) ||
                    candidate.SessionId != viewer.SessionId) continue;
                IntPtr token;
                if (!OpenProcessToken(h, 8, out token)) continue;
                try { using (var id = new WindowsIdentity(token)) if (id.User != null && id.User.Value == originalSid) return true; }
                finally { CloseHandle(token); }
            }
            return false;
        }

        internal static bool RestartInOriginalClient(string root, string originalSid)
        {
            using (var client = Process.GetCurrentProcess())
            {
                IntPtr token;
                if (!OpenProcessToken(client.SafeHandle, 8, out token)) return false;
                try
                {
                    using (var identity = new WindowsIdentity(token))
                        if (identity.User == null || identity.User.Value != originalSid ||
                            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) || client.SessionId == 0) return false;
                }
                finally { CloseHandle(token); }
            }
            if (WasRunning(root, originalSid)) return true;
            string launcher = Path.Combine(root, "opssh.exe");
            if (!File.Exists(launcher)) launcher = Path.Combine(root, "opssh-tray.exe");
            if (!File.Exists(launcher)) return false;
            using (var launched = Process.Start(new ProcessStartInfo(launcher) { WorkingDirectory = root, UseShellExecute = false }))
                return launched != null;
        }

        internal static bool OtherCopyRunning(string root)
        {
            foreach (string name in new[] { "opssh-tray", "opssh-core", "opssh-agent-helper" })
            {
                string flat = Path.Combine(root, name + ".exe");
                string runtime = Path.Combine(root, "opssh-runtime", name + ".exe");
                foreach (var process in Process.GetProcessesByName(name))
                using (process)
                using (var handle = OpenProcess(Limited, false, process.Id))
                {
                    if (handle.IsInvalid || WaitForSingleObject(handle, 0) == 0) continue;
                    string image = Image(handle);
                    if (!String.Equals(image, flat, StringComparison.OrdinalIgnoreCase) &&
                        !String.Equals(image, runtime, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        internal static bool StopAndWait(string root)
        {
            var until = Stopwatch.StartNew();
            var owned = new List<SafeProcessHandle>();
            var legacy = new List<UniqueProcess>();
            bool signaledTray = false;
            try
            {
                foreach (string name in new[] { "opssh-tray", "opssh-core", "opssh-agent-helper" })
                {
                    var flat = Path.Combine(root, name + ".exe");
                    var runtime = Path.Combine(root, "opssh-runtime", name + ".exe");
                    foreach (var candidate in Process.GetProcessesByName(name))
                    using (candidate)
                    {
                        var handle = OpenProcess(Limited, false, candidate.Id);
                        bool retain = false;
                        try
                        {
                            if (handle.IsInvalid)
                            {
                                int error = Marshal.GetLastWin32Error();
                                if (error == 87 || error == 5 && !UsesInstalledFile(candidate.Id, flat, runtime)) continue;
                                throw new Win32Exception(error);
                            }
                            string image = Image(handle);
                            bool previous = String.Equals(image, flat, StringComparison.OrdinalIgnoreCase);
                            if (!previous && !String.Equals(image, runtime, StringComparison.OrdinalIgnoreCase)) continue;
                            owned.Add(handle);
                            retain = true;
                            if (name != "opssh-tray") continue;
                            long created, exit, kernel, user;
                            if (!GetProcessTimes(handle, out created, out exit, out kernel, out user)) throw new Win32Exception();
                            string eventName = TrayShutdown.Name(candidate.Id, created);
                            using (var request = OpenEvent(2, false, eventName))
                            {
                                if (!request.IsInvalid)
                                {
                                    if (!SetEvent(request)) throw new Win32Exception();
                                    signaledTray = true;
                                }
                                else if (previous && Marshal.GetLastWin32Error() == 2)
                                    legacy.Add(new UniqueProcess { Pid = candidate.Id, Created = created });
                                else if (WaitForSingleObject(handle, 0) != 0) throw new Win32Exception();
                            }
                        }
                        finally { if (!retain) handle.Dispose(); }
                    }
                }
                if (legacy.Count > 0) RequestPreviousTrayExit(legacy.ToArray());
                foreach (var process in owned)
                {
                    int remaining = (int)Math.Max(0, 20000 - until.ElapsedMilliseconds);
                    if (WaitForSingleObject(process, (uint)remaining) != 0)
                        throw new IOException("The registered application is still running.");
                }
                return signaledTray;
            }
            finally { foreach (var process in owned) process.Dispose(); }
        }

        [StructLayout(LayoutKind.Sequential, Pack=4)]
        private struct UniqueProcess { internal int Pid; internal long Created; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack=4)]
        private struct ProcessInfo
        {
            internal UniqueProcess Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=256)] internal string AppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] internal string ServiceName;
            internal uint Type, Status, Session;
            internal int Restartable;
        }

        // A standard user may not open an identically named process in another
        // profile. Ask Restart Manager whether that PID uses either registered file.
        private static bool UsesInstalledFile(int pid, params string[] candidates)
        {
            foreach (var affected in FileUsers(Array.FindAll(candidates, File.Exists)))
                if (affected.Process.Pid == pid) return true;
            return false;
        }

        private static int DeleteAccessError(string path)
        {
            using (var file = CreateFile(path, 0x10000, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
                return file.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        }

        internal static bool HasDeleteSharingConflict(string[] payload)
        {
            foreach (string path in payload)
            {
                int error = DeleteAccessError(path);
                // Only a confirmed sharing conflict is conclusive before authorized shutdown.
                if (error == 32 || error == 33) return true;
            }
            return false;
        }

        internal static bool CanReplaceFiles(string root, string[] payload, bool allowSupervised)
        {
            var files = new List<string>();
            foreach (string path in payload)
            {
                try
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
                    // A data file need not be mapped as a module for another
                    // process to hold it without delete sharing.
                    if (!allowSupervised)
                    {
                        int error = DeleteAccessError(path);
                        if (error == 2 || error == 3) continue;
                        if (error != 0) return false;
                    }
                    files.Add(path);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            foreach (var affected in FileUsers(files.ToArray()))
            {
                if (!allowSupervised) return false;
                using (var process = OpenProcess(Limited, false, affected.Process.Pid))
                {
                    if (process.IsInvalid || WaitForSingleObject(process, 0) == 0) return false;
                    long created, terminated, kernel, user;
                    if (!GetProcessTimes(process, out created, out terminated, out kernel, out user) ||
                        created != affected.Process.Created) return false;
                    string image = Image(process);
                    string name = Path.GetFileName(image);
                    if (!name.Equals("opssh-tray.exe", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("opssh-core.exe", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("opssh-agent-helper.exe", StringComparison.OrdinalIgnoreCase)) return false;
                    if (!image.Equals(Path.Combine(root, name), StringComparison.OrdinalIgnoreCase) &&
                        !image.Equals(Path.Combine(root, "opssh-runtime", name), StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
            return true;
        }

        private static ProcessInfo[] FileUsers(string[] files)
        {
            if (files.Length == 0) return new ProcessInfo[0];
            uint session;
            if (RmStartSession(out session, 0, new StringBuilder(33)) != 0) throw new IOException();
            try
            {
                if (RmRegisterFiles(session, (uint)files.Length, files, 0, IntPtr.Zero, 0, IntPtr.Zero) != 0)
                    throw new IOException();
                uint count = 8;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    var affected = new ProcessInfo[count];
                    uint needed, reasons;
                    int result = RmGetList(session, out needed, ref count, affected, out reasons);
                    if (result == 0)
                    {
                        Array.Resize(ref affected, checked((int)count));
                        return affected;
                    }
                    if (result != 234 || needed > 4096) throw new IOException();
                    count = needed;
                }
                throw new IOException();
            }
            finally { RmEndSession(session); }
        }

        private static void RequestPreviousTrayExit(UniqueProcess[] processes)
        {
            uint session;
            var key = new StringBuilder(33);
            if (RmStartSession(out session, 0, key) != 0) throw new IOException("Cannot request normal application shutdown.");
            try
            {
                if (RmRegisterResources(session, 0, IntPtr.Zero, (uint)processes.Length, processes, 0, IntPtr.Zero) != 0 ||
                    RmShutdown(session, 0, IntPtr.Zero) != 0)
                    throw new IOException("The previous tray could not close normally.");
            }
            finally { RmEndSession(session); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out IntPtr token);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeWaitHandle OpenEvent(uint access, bool inherit, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetEvent(SafeWaitHandle handle);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern uint RmStartSession(out uint session, uint flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern uint RmRegisterResources(uint session, uint files, IntPtr names, uint applications, [In] UniqueProcess[] processes, uint services, IntPtr serviceNames);
        [DllImport("rstrtmgr.dll", EntryPoint="RmRegisterResources", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern uint RmRegisterFiles(uint session, uint count, [In, MarshalAs(UnmanagedType.LPArray, ArraySubType=UnmanagedType.LPWStr)] string[] files,
            uint apps, IntPtr processes, uint services, IntPtr names);
        [DllImport("rstrtmgr.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[] processes, out uint reasons);
        [DllImport("rstrtmgr.dll")]
        private static extern uint RmShutdown(uint session, uint flags, IntPtr callback);
        [DllImport("rstrtmgr.dll")]
        private static extern uint RmEndSession(uint session);
    }
}
