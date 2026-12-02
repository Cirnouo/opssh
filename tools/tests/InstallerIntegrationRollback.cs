using System;
using System.IO;
using System.Security.Principal;
using Microsoft.Win32;
using Opssh.Installation;

// The standard-user fixture must never call machine Task Scheduler operations.
namespace Opssh.Installation
{
    internal static class StartupTasks
    {
        internal static string[] Capture(string launcher) { throw new InvalidOperationException(); }
        internal static void RemoveFolder(string launcher) { throw new InvalidOperationException(); }
        internal static bool InstallFolder() { throw new InvalidOperationException(); }
        internal static void Restore(string launcher, string[] saved) { throw new InvalidOperationException(); }
    }
}

internal static class InstallerIntegrationRollback
{
    private static void Require(bool value)
    {
        if (!value) throw new InvalidDataException();
    }

    private static int Main(string[] args)
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (args.Length != 2 || identity.User == null || identity.User.Value != args[0] ||
                new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 2;
            string sid = args[0];
            string instance = Guid.NewGuid().ToString("N");
            string nonce = Guid.NewGuid().ToString("N");
            string retry = Guid.NewGuid().ToString("N");
            string launcher = Path.Combine(Path.GetFullPath(args[1]), "integration-fixture", "opssh.exe");
            string command = "\"" + launcher + "\"";
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "opssh");
            string scoped = Path.Combine(folder, "system-agent-" + instance + ".json");
            string staged = Path.Combine(folder, ".agent-remove-" + nonce + ".tmp");
            const string content = "{\"version\":2,\"enabled\":false}";
            using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                if (run.GetValue("opssh") != null || File.Exists(scoped) || File.Exists(staged)) return 2;
                try
                {
                    File.WriteAllText(scoped, content);
                    run.SetValue("opssh", command);
                    InstallIntegrations.Apply(nonce, launcher, false, true, sid, instance, false);
                    InstallIntegrations.VerifyCommit(nonce, launcher, false, sid);
                    Require(run.GetValue("opssh") == null && !File.Exists(scoped) && File.ReadAllText(staged) == content);
                    // The subsequent machine commit rejects. Original-user verification
                    // must still allow MSI to restore both independent integrations.
                    InstallIntegrations.Rollback(nonce, launcher, false, sid);
                    Require(Object.Equals(run.GetValue("opssh"), command) && File.ReadAllText(scoped) == content && !File.Exists(staged));

                    InstallIntegrations.Apply(nonce, launcher, false, true, sid, instance, false);
                    InstallIntegrations.VerifyCommit(nonce, launcher, false, sid);
                    bool retained = false;
                    using (File.Open(staged, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        try { InstallIntegrations.Cleanup(nonce, launcher, false, sid); }
                        catch (IOException) { retained = true; }
                    }
                    Require(retained && File.Exists(staged));
                    InstallIntegrations.Apply(retry, launcher, false, true, sid, instance, false);
                    Require(!File.Exists(staged) && !File.Exists(scoped) && run.GetValue("opssh") == null);
                    InstallIntegrations.Rollback(retry, launcher, false, sid);
                    return 0;
                }
                catch (Exception) { return 1; }
                finally
                {
                    if (Object.Equals(run.GetValue("opssh"), command)) run.DeleteValue("opssh", false);
                    File.Delete(scoped);
                    File.Delete(staged);
                }
            }
        }
    }
}
