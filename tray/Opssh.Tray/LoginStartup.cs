using System.Security;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Opssh.Installation;

namespace Opssh.Tray;

internal enum LoginStartupStatus { Off, On, Conflict, Unavailable }

internal static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "opssh";

    internal static LoginStartupStatus Read()
    {
        var executable = Launcher();
        var command = Command(executable);
        if (command is null)
            return LoginStartupStatus.Unavailable;

        try
        {
            if (IsMachineInstallation(executable!))
                return (LoginStartupStatus)StartupTasks.Configure(executable!, null);
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return Read(key, command);
        }
        catch (Exception e) when (Unavailable(e))
        {
            return LoginStartupStatus.Unavailable;
        }
    }

    internal static LoginStartupStatus Set(bool enabled)
    {
        var executable = Launcher();
        var command = Command(executable);
        if (command is null)
            return LoginStartupStatus.Unavailable;

        try
        {
            if (IsMachineInstallation(executable!))
                return (LoginStartupStatus)StartupTasks.Configure(executable!, enabled);
            using var key = enabled ? Registry.CurrentUser.CreateSubKey(RunKey) :
                Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            var status = Read(key, command);
            if (status == LoginStartupStatus.Conflict || key is null)
                return status;

            if (enabled && status == LoginStartupStatus.Off)
                key.SetValue(ValueName, command, RegistryValueKind.String);
            else if (!enabled && status == LoginStartupStatus.On)
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            return Read(key, command);
        }
        catch (Exception e) when (Unavailable(e))
        {
            return LoginStartupStatus.Unavailable;
        }
    }

    private static LoginStartupStatus Read(RegistryKey? key, string command)
    {
        var value = key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value is not null && key!.GetValueKind(ValueName) != RegistryValueKind.String
            ? LoginStartupStatus.Conflict
            : Classify(value, command);
    }

    internal static LoginStartupStatus Classify(object? value, string? command)
    {
        if (command is null)
            return LoginStartupStatus.Unavailable;
        if (value is null)
            return LoginStartupStatus.Off;
        return value is string text && string.Equals(text, command, StringComparison.OrdinalIgnoreCase)
            ? LoginStartupStatus.On
            : LoginStartupStatus.Conflict;
    }

    internal static string? Launcher()
    {
        var process = Environment.ProcessPath;
        if (process is null || Path.GetDirectoryName(process) is not { } runtime ||
            !Path.GetFileName(runtime).Equals("opssh-runtime", StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(runtime) is not { } root)
            return process;
        var entry = Path.Combine(root, "opssh.exe");
        return File.Exists(entry) ? entry : null;
    }

    private static bool IsMachineInstallation(string launcher)
    {
        if (!Path.GetFileName(launcher).Equals("opssh.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"Software\opssh\Installer");
        return key?.GetValue("InstallDirectory", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string directory &&
            string.Equals(Path.TrimEndingDirectorySeparator(directory), Path.GetDirectoryName(launcher), StringComparison.OrdinalIgnoreCase);
    }

    internal static string? DefaultAgentFileName()
    {
        try { return FindDefaultAgentFile(); }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static string? FindDefaultAgentFile()
    {
        var launcher = Launcher();
        if (launcher is null || !Path.GetFileName(launcher).Equals("opssh.exe", StringComparison.OrdinalIgnoreCase))
            return "system-agent.json";
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(@"Software\opssh\Installer");
            if (key?.GetValue("InstallDirectory", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string directory ||
                !string.Equals(Path.TrimEndingDirectorySeparator(directory), Path.GetDirectoryName(launcher), StringComparison.OrdinalIgnoreCase))
                continue;
            var instance = key.GetValue("Instance", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (Guid.TryParseExact(instance, "N", out var id) && id != Guid.Empty)
                return "system-agent-" + id.ToString("N") + ".json";
            return null;
        }
        return "system-agent.json";
    }

    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException or
        SecurityException or COMException or InvalidOperationException or TypeLoadException or System.Xml.XmlException;

    internal static string? Command(string? path) =>
        path is { Length: > 0 and <= 258 } && Path.IsPathFullyQualified(path) &&
        (Path.GetFileName(path).Equals("opssh-tray.exe", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).Equals("opssh.exe", StringComparison.OrdinalIgnoreCase)) &&
        !path.Any(c => char.IsControl(c) || c == '"')
            ? $"\"{path}\""
            : null;
}
