using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Opssh.Installation
{
    // Rollback records contain only the installation fingerprint and the
    // identifiers needed to recreate this install's fixed, least-privilege tasks.
    internal static class InstallIntegrations
    {
        private const string ProductKey = @"Software\opssh";
        private const string PendingKey = "InstallationRollback";
        private const string Pending = ProductKey + "\\" + PendingKey;
        private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";

        private static void Validate(string nonce, bool machine, string sid)
        {
            Guid id;
            if (!Guid.TryParseExact(nonce, "N", out id) || id.ToString("N") != nonce ||
                new SecurityIdentifier(sid).Value != sid) throw new InvalidDataException();
            using (var identity = WindowsIdentity.GetCurrent())
            {
                if (machine && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new UnauthorizedAccessException();
                if (!machine && (identity.User == null || identity.User.Value != sid))
                    throw new UnauthorizedAccessException();
            }
        }

        private static RegistryKey Hive(bool machine, string sid, bool writable)
        {
            if (machine) return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using (var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64))
            {
                var hive = users.OpenSubKey(sid, writable);
                if (hive == null) throw new IOException("The original user's registry is unavailable.");
                return hive;
            }
        }

        private static RegistryKey Begin(RegistryKey hive, string nonce, bool machine)
        {
            if (!machine) return hive.CreateSubKey(Pending + "\\" + nonce, true);
            var descriptor = new RegistrySecurity();
            descriptor.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;KA;;;SY)(A;;KA;;;BA)");
            // Give the application key its normal inherited access. Setup and the tray
            // read installation metadata there with the original user's token.
            using (var product = hive.CreateSubKey(ProductKey, true))
            using (var journal = product.CreateSubKey(PendingKey, RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryOptions.None, descriptor))
            {
                var key = journal.CreateSubKey(nonce, RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryOptions.None, descriptor);
                try
                {
                    var flags = AccessControlSections.Owner | AccessControlSections.Access;
                    var security = key.GetAccessControl(flags);
                    if (!security.AreAccessRulesProtected || security.GetSecurityDescriptorSddlForm(flags) != descriptor.GetSecurityDescriptorSddlForm(flags))
                        throw new UnauthorizedAccessException();
                    return key;
                }
                catch
                {
                    key.Dispose();
                    throw;
                }
            }
        }

        private static string Binding(string launcher)
        {
            if (!Path.IsPathRooted(launcher) || !Path.GetFileName(launcher).Equals("opssh.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.Unicode.GetBytes(Path.GetFullPath(launcher).ToUpperInvariant())));
        }

        private static string Command(string launcher, string variant)
        {
            if (variant == "launcher") return "\"" + launcher + "\"";
            string root = Path.GetDirectoryName(launcher);
            if (variant == "legacy") return "\"" + Path.Combine(root, "opssh-tray.exe") + "\"";
            if (variant == "runtime") return "\"" + Path.Combine(root, "opssh-runtime", "opssh-tray.exe") + "\"";
            return null;
        }

        private static string Variant(RegistryKey hive, string launcher)
        {
            using (var run = hive.OpenSubKey(Run))
            {
                if (run == null) return "none";
                var value = run.GetValue("opssh", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value == null) return "none";
                if (run.GetValueKind("opssh") == RegistryValueKind.String)
                    foreach (string v in new[] { "launcher", "legacy", "runtime" })
                        if (String.Equals(value as string, Command(launcher, v), StringComparison.OrdinalIgnoreCase)) return v;
                return "other";
            }
        }

        internal static void Apply(string nonce, string launcher, bool machine, bool removing, string originalSid,
            string instance, bool legacy)
        {
            Validate(nonce, machine, originalSid);
            string binding = Binding(launcher);
            using (var hive = Hive(machine, originalSid, true))
            using (var record = Begin(hive, nonce, machine))
            {
                RetryCommittedCleanup(hive, binding, machine, originalSid);
                if (record.GetValue("Ready") == null)
                {
                    record.SetValue("Binding", binding);
                    record.SetValue("Removing", removing ? 1 : 0);
                    if (machine) record.SetValue("Tasks", StartupTasks.Capture(launcher), RegistryValueKind.MultiString);
                    else
                    {
                        string before = Variant(hive, launcher);
                        record.SetValue("Run", before);
                        record.SetValue("Instance", instance);
                        record.SetValue("Migrate", legacy && (before == "legacy" || before == "runtime") ? 1 : 0);
                    }
                    record.SetValue("Ready", 1);
                    record.Flush();
                }
                if (!String.Equals(record.GetValue("Binding") as string, binding, StringComparison.Ordinal) ||
                    !Object.Equals(record.GetValue("Removing"), removing ? 1 : 0)) throw new InvalidDataException();
                if (machine)
                {
                    if (removing) StartupTasks.RemoveFolder(launcher);
                    else StartupTasks.InstallFolder();
                }
                else
                {
                    string before = record.GetValue("Run") as string;
                    bool migrate = Object.Equals(record.GetValue("Migrate"), 1);
                    UserAgentChoice.Update("apply", record, nonce, originalSid, instance, removing, migrate);
                    if (removing && Command(launcher, before) != null && Variant(hive, launcher) == before)
                        using (var run = hive.OpenSubKey(Run, true)) { if (run != null) run.DeleteValue("opssh", false); }
                    else if (migrate && Variant(hive, launcher) == before)
                        using (var run = hive.OpenSubKey(Run, true)) run.SetValue("opssh", Command(launcher, "launcher"));
                }
            }
        }

        internal static void Rollback(string nonce, string launcher, bool machine, string originalSid)
        {
            Validate(nonce, machine, originalSid);
            using (var hive = Hive(machine, originalSid, true))
            {
                using (var record = hive.OpenSubKey(Pending + "\\" + nonce))
                {
                    if (record == null) return;
                    if (record.GetValue("Ready") != null)
                    {
                        if (!String.Equals(record.GetValue("Binding") as string, Binding(launcher), StringComparison.Ordinal)) throw new InvalidDataException();
                        if (machine)
                        {
                            var prior = record.GetValue("Tasks") as string[];
                            if (prior == null) throw new InvalidDataException();
                            StartupTasks.Restore(launcher, prior);
                        }
                        else
                        {
                            bool remove = Object.Equals(record.GetValue("Removing"), 1);
                            bool migrate = Object.Equals(record.GetValue("Migrate"), 1);
                            UserAgentChoice.Update("undo", record, nonce, originalSid, record.GetValue("Instance") as string, remove, migrate);
                            string before = record.GetValue("Run") as string;
                            string command = Command(launcher, before);
                            string current = Variant(hive, launcher);
                            if (command != null && (remove && current == "none" || migrate && current == "launcher"))
                                using (var run = hive.CreateSubKey(Run)) run.SetValue("opssh", command, RegistryValueKind.String);
                            else if ((remove || migrate) && command != null && current != before) throw new IOException("The startup entry changed.");
                        }
                    }
                }
                hive.DeleteSubKey(Pending + "\\" + nonce, false);
            }
        }

        internal static void VerifyCommit(string nonce, string launcher, bool machine, string originalSid)
        {
            Validate(nonce, machine, originalSid);
            using (var hive = Hive(machine, originalSid, false))
            using (var record = hive.OpenSubKey(Pending + "\\" + nonce))
            {
                if (record == null || !Object.Equals(record.GetValue("Ready"), 1) ||
                    !String.Equals(record.GetValue("Binding") as string, Binding(launcher), StringComparison.Ordinal))
                    throw new InvalidDataException();
                if (!machine)
                    UserAgentChoice.Update("verify", record, nonce, originalSid, record.GetValue("Instance") as string,
                        Object.Equals(record.GetValue("Removing"), 1), Object.Equals(record.GetValue("Migrate"), 1));
            }
        }

        private static void CleanRecord(RegistryKey hive, string nonce, string binding, bool machine, string sid)
        {
            using (var record = hive.OpenSubKey(Pending + "\\" + nonce))
            {
                if (record == null || !Object.Equals(record.GetValue("Committed"), 1) ||
                    !String.Equals(record.GetValue("Binding") as string, binding, StringComparison.Ordinal)) return;
                if (!machine)
                    UserAgentChoice.Update("commit", record, nonce, sid, record.GetValue("Instance") as string,
                        Object.Equals(record.GetValue("Removing"), 1), Object.Equals(record.GetValue("Migrate"), 1));
            }
            hive.DeleteSubKey(Pending + "\\" + nonce, false);
        }

        private static void RetryCommittedCleanup(RegistryKey hive, string binding, bool machine, string sid)
        {
            // A missing commit marker can still belong to a rollback. Keep it intact.
            try
            {
                using (var pending = hive.OpenSubKey(Pending))
                {
                    if (pending == null || pending.SubKeyCount > 128) return;
                    foreach (var nonce in pending.GetSubKeyNames())
                    {
                        Guid id;
                        if (!Guid.TryParseExact(nonce, "N", out id) || id.ToString("N") != nonce) continue;
                        try { CleanRecord(hive, nonce, binding, machine, sid); }
                        catch (Exception) { }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }

        internal static void Cleanup(string nonce, string launcher, bool machine, string originalSid)
        {
            Validate(nonce, machine, originalSid);
            string binding = Binding(launcher);
            using (var hive = Hive(machine, originalSid, true))
            {
                using (var record = hive.OpenSubKey(Pending + "\\" + nonce, true))
                {
                    if (record == null) return;
                    if (!Object.Equals(record.GetValue("Ready"), 1) ||
                        !String.Equals(record.GetValue("Binding") as string, binding, StringComparison.Ordinal))
                        throw new InvalidDataException();
                    record.SetValue("Committed", 1);
                    record.Flush();
                }
                CleanRecord(hive, nonce, binding, machine, originalSid);
            }
        }
    }
}
