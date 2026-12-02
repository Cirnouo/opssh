using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Windows.AppNotifications;

namespace Opssh.Tray;

// The tray owns one Windows notification registration. Delivery is handled on the dispatcher.
internal sealed class AppNotifications(Action<string, string, string> activated) : IDisposable
{
    internal const string Startup = "opsshStartup";
    internal const string Signing = "opsshSigning";
    private AppNotificationManager? manager;
    private bool disposed;
    private const string RegistrationKey = @"Software\opssh\NotificationUse";

    private static string? InstalledInstance()
    {
        var file = LoginStartup.DefaultAgentFileName();
        if (file is null || !file.StartsWith("system-agent-", StringComparison.Ordinal) ||
            !file.EndsWith(".json", StringComparison.Ordinal)) return null;
        var value = file["system-agent-".Length..^5];
        return Guid.TryParseExact(value, "N", out _) ? value : null;
    }

    private static void SetRegistrationMarker(bool active)
    {
        var id = InstalledInstance();
        if (id is null) return;
        using var key = active ? Registry.CurrentUser.CreateSubKey(RegistrationKey) :
            Registry.CurrentUser.OpenSubKey(RegistrationKey, writable: true);
        if (active) key!.SetValue(id, 1, RegistryValueKind.DWord);
        else key?.DeleteValue(id, throwOnMissingValue: false);
    }

    internal static bool RemoveInstalledRegistration(string instance, string sid)
    {
        using var user = WindowsIdentity.GetCurrent();
        if (instance != InstalledInstance() || user.User?.Value != sid ||
            new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistrationKey);
            if (key?.GetValue(instance) is not 1) return true;
            if (!AppNotificationManager.IsSupported()) return false;
            try { AppNotificationManager.Default.UnregisterAll(); }
            catch (Exception e) when (e.HResult is unchecked((int)0x80070490) or unchecked((int)0x80070002)) { }
            SetRegistrationMarker(false);
            return true;
        }
        catch (Exception e) when (Unavailable(e)) { return false; }
    }

    internal bool IsAvailable()
    {
        if (disposed)
            return false;
        try
        {
            if (manager is null)
            {
                if (!AppNotificationManager.IsSupported())
                    return false;
                var next = AppNotificationManager.Default;
                next.NotificationInvoked += OnInvoked;
                try { SetRegistrationMarker(true); next.Register(); }
                catch
                {
                    next.NotificationInvoked -= OnInvoked;
                    throw;
                }
                manager = next;
            }
            return manager.Setting == AppNotificationSetting.Enabled;
        }
        catch (Exception e) when (Unavailable(e)) { return false; }
    }

    internal uint Show(Func<AppNotification> build)
    {
        if (!IsAvailable())
            return 0;
        try
        {
            var notification = build();
            manager!.Show(notification);
            return notification.Id;
        }
        catch (Exception e) when (Unavailable(e)) { return 0; }
    }

    private void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        try
        {
            var arguments = args.Arguments;
            if (arguments.Count != 2 || !arguments.TryGetValue("choice", out var choice) ||
                choice is not { Length: > 0 and <= 11 })
                return;
            if (arguments.TryGetValue(Signing, out var nonce) && nonce is { Length: 32 })
                activated(Signing, nonce, choice);
            else if (arguments.TryGetValue(Startup, out nonce) && nonce is { Length: 32 })
                activated(Startup, nonce, choice);
        }
        catch (Exception e) when (Unavailable(e)) { }
    }

    internal async Task RemoveAsync(uint id)
    {
        if (id == 0 || manager is not { } current)
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await current.RemoveByIdAsync(id).AsTask(timeout.Token).WaitAsync(timeout.Token); }
        catch (Exception e) when (Unavailable(e) || e is OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (manager is { } current)
        {
            manager = null;
            current.NotificationInvoked -= OnInvoked;
            try { current.UnregisterAll(); SetRegistrationMarker(false); }
            catch (Exception e) when (Unavailable(e)) { }
        }
    }

    internal static bool Unavailable(Exception e) => e is ExternalException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or NotSupportedException or TypeLoadException or TypeInitializationException or
        IOException or SecurityException;
}
