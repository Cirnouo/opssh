using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Opssh.Installation
{
    // A request closes exactly one normally running tray, which then closes its
    // supervised core. No machine settings can be changed through this event.
    internal sealed class TrayShutdown : IDisposable
    {
        private readonly EventWaitHandle signal;
        private readonly RegisteredWaitHandle registration;

        internal static string Name(int pid, long created)
        {
            return @"Global\opssh-remove-" + pid.ToString(CultureInfo.InvariantCulture) + "-" +
                created.ToString("x16", CultureInfo.InvariantCulture);
        }

        internal TrayShutdown(Action close)
        {
            using (var process = Process.GetCurrentProcess())
            using (var identity = WindowsIdentity.GetCurrent())
            {
                if (identity.User == null) throw new InvalidOperationException();
                string security = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;" + identity.User.Value + ")";
                IntPtr sd;
                if (!ConvertStringSecurityDescriptorToSecurityDescriptor(security, 1, out sd, IntPtr.Zero))
                    throw new Win32Exception();
                try
                {
                    var attributes = new Attributes { Length = Marshal.SizeOf(typeof(Attributes)), Descriptor = sd };
                    var handle = CreateEvent(ref attributes, true, false, Name(process.Id, process.StartTime.ToFileTimeUtc()));
                    int error = Marshal.GetLastWin32Error();
                    if (handle.IsInvalid || error == 183)
                    {
                        handle.Dispose();
                        throw new Win32Exception(error);
                    }
                    signal = new EventWaitHandle(false, EventResetMode.ManualReset);
                    var old = signal.SafeWaitHandle;
                    signal.SafeWaitHandle = handle;
                    old.Dispose();
                }
                finally { LocalFree(sd); }
            }
            registration = ThreadPool.RegisterWaitForSingleObject(signal, delegate { close(); }, null, Timeout.Infinite, true);
        }

        public void Dispose()
        {
            registration.Unregister(null);
            signal.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Attributes { internal int Length; internal IntPtr Descriptor; internal int Inherit; }
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out IntPtr sd, IntPtr size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeWaitHandle CreateEvent(ref Attributes attributes, bool manual, bool initial, string name);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
