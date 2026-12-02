using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static class NotificationRetirement
{
    internal static bool Registered(string sid, string instance)
    {
        Guid id;
        if (new SecurityIdentifier(sid).Value != sid || !Guid.TryParseExact(instance, "N", out id) ||
            id == Guid.Empty || id.ToString("N") != instance) throw new InvalidDataException();
        using (var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64))
        using (var key = users.OpenSubKey(sid + @"\Software\opssh\NotificationUse"))
            return key != null && Object.Equals(key.GetValue(instance), 1);
    }

    private static int TokenValue(IntPtr token, int property)
    {
        int value, size;
        if (!GetTokenInformation(token, property, out value, sizeof(int), out size)) throw new Win32Exception();
        return value;
    }

    internal static void Run(string root, string instance, string sid)
    {
        using (var current = WindowsIdentity.GetCurrent())
        {
            if (current.User == null || current.User.Value != sid) throw new UnauthorizedAccessException();
            int session = TokenValue(current.Token, 12); // TokenSessionId
            if (session == 0) throw new UnauthorizedAccessException();
            IntPtr linked = IntPtr.Zero;
            try
            {
                int size;
                if (TokenValue(current.Token, 20) != 0 &&
                    !GetLinkedToken(current.Token, 19, out linked, IntPtr.Size, out size)) throw new Win32Exception();
                using (var user = new WindowsIdentity(linked == IntPtr.Zero ? current.Token : linked))
                {
                    if (user.User == null || user.User.Value != sid || TokenValue(user.Token, 12) != session ||
                        TokenValue(user.Token, 20) != 0 || new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                        throw new UnauthorizedAccessException();
                    var directory = Path.Combine(root, "opssh-runtime");
                    var tray = Path.Combine(directory, "opssh-tray.exe");
                    var command = new StringBuilder("\"" + tray + "\" --unregister-notifications " + instance + " " + sid);
                    RunTray(user, tray, directory, command);
                }
            }
            finally { if (linked != IntPtr.Zero) CloseHandle(linked); }
        }
        if (Registered(sid, instance)) throw new IOException();
    }

    private static void RunTray(WindowsIdentity user, string tray, string directory, StringBuilder command)
    {
        SafeAccessTokenHandle primary;
        if (!DuplicateTokenEx(user.Token, 0x000B, IntPtr.Zero, 2, 1, out primary)) throw new Win32Exception();
        using (primary)
        {
            IntPtr environment;
            if (!CreateEnvironmentBlock(out environment, primary, false)) throw new Win32Exception();
            try
            {
                var start = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)), Desktop = @"winsta0\default" };
                ProcessInfo child;
                // CreateProcessAsUser keeps the verified token's logon session. Never
                // fall back to starting the installed tray as the MSI service or administrator.
                if (!CreateProcessAsUser(primary, tray, command, IntPtr.Zero, IntPtr.Zero, false,
                    0x400, environment, directory, ref start, out child)) throw new Win32Exception();
                CloseHandle(child.Thread);
                using (var process = new SafeProcessHandle(child.Process, true))
                {
                    if (WaitForSingleObject(process, 30000) != 0)
                    {
                        TerminateProcess(process, 1);
                        WaitForSingleObject(process, 3000);
                        throw new IOException();
                    }
                    int exit;
                    if (!GetExitCodeProcess(process, out exit) || exit != 0) throw new IOException();
                }
            }
            finally { DestroyEnvironmentBlock(environment); }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string Reserved, Desktop, Title;
        internal int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        internal short Show, ReservedSize;
        internal IntPtr ReservedData, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { internal IntPtr Process, Thread; internal int Pid, Tid; }
    [DllImport("advapi32.dll", SetLastError=true)]
    private static extern bool GetTokenInformation(IntPtr token, int info, out int value, int size, out int needed);
    [DllImport("advapi32.dll", EntryPoint="GetTokenInformation", ExactSpelling=true, SetLastError=true)]
    private static extern bool GetLinkedToken(IntPtr token, int info, out IntPtr value, int size, out int needed);
    [DllImport("advapi32.dll", SetLastError=true)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out SafeAccessTokenHandle primary);
    [DllImport("userenv.dll", SetLastError=true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(IntPtr environment);
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string image, StringBuilder command, IntPtr processSecurity,
        IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo start, out ProcessInfo process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int code);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
}
