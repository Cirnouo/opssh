using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;

namespace Opssh.Installation
{
    // Only the journal for this installation lifetime is retired. Other Windows
    // profiles keep their own data and a later installation gets a new lifetime.
    internal static class UserAgentChoice
    {
        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int info, out IntPtr linked, int size, out int needed);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private static bool AsOriginalUser(string sid, bool removing, Action<string> action)
        {
            using (var current = WindowsIdentity.GetCurrent())
            {
                if (current.User == null || current.User.Value != sid) throw new UnauthorizedAccessException();
                IntPtr linked = IntPtr.Zero;
                try
                {
                    if (new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator))
                    {
                        int size;
                        if (!GetTokenInformation(current.Token, 19, out linked, IntPtr.Size, out size))
                        {
                            int error = Marshal.GetLastWin32Error();
                            if (error == 1312) return false;
                            throw new Win32Exception(error);
                        }
                    }
                    using (var limited = linked == IntPtr.Zero ? null : new WindowsIdentity(linked))
                    {
                        var user = limited ?? current;
                        if (user.User == null || user.User.Value != sid ||
                            new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                            throw new UnauthorizedAccessException();
                        // Windows can return a linked token that identifies the user without authorizing profile access.
                        if (user.ImpersonationLevel == TokenImpersonationLevel.Identification ||
                            user.ImpersonationLevel == TokenImpersonationLevel.Anonymous)
                        {
                            if (removing) return false;
                            throw new UnauthorizedAccessException();
                        }
                        using (var impersonation = limited == null ? null : limited.Impersonate())
                        {
                            var local = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
                            IntPtr result;
                            Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref local, 0, user.Token, out result));
                            try
                            {
                                string folder = Path.Combine(Marshal.PtrToStringUni(result), "opssh");
                                if (!Directory.Exists(folder)) return false;
                                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException();
                                action(folder);
                                return true;
                            }
                            finally { Marshal.FreeCoTaskMem(result); }
                        }
                    }
                }
                finally { if (linked != IntPtr.Zero) CloseHandle(linked); }
            }
        }

        private static string Digest(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException();
                using (var stream = File.OpenRead(path))
                using (var sha = SHA256.Create())
                {
                    if (stream.Length < 1 || stream.Length > 4096) throw new InvalidDataException();
                    return Convert.ToBase64String(sha.ComputeHash(stream));
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        internal static void Update(string stage, RegistryKey record, string nonce, string sid, string instance,
            bool remove, bool migrate)
        {
            if (!remove && !migrate || String.IsNullOrEmpty(instance)) return;
            Guid id;
            if (!Guid.TryParseExact(instance, "N", out id) || id == Guid.Empty ||
                id.ToString("N") != instance) throw new InvalidDataException();
            string proof = record.GetValue("AgentJournal") as string;
            if (stage != "apply" && proof == null) return;
            bool usedProfile = AsOriginalUser(sid, remove, delegate(string folder)
            {
                string scoped = Path.Combine(folder, "system-agent-" + instance + ".json");
                string from = remove ? scoped : Path.Combine(folder, "system-agent.json");
                string to = remove ? Path.Combine(folder, ".agent-remove-" + nonce + ".tmp") : scoped;
                if (stage == "apply" && proof == null)
                {
                    proof = Digest(from);
                    if (proof == null) return;
                    if (Digest(to) != null) throw new IOException();
                    record.SetValue("AgentJournal", proof);
                    record.Flush();
                }
                if (proof == null) return;
                string source = Digest(from);
                string target = Digest(to);
                if (stage == "verify")
                {
                    if (source != null || target != proof) throw new IOException();
                }
                else if (stage == "commit")
                {
                    if (!remove || target == null) return;
                    if (target != proof) throw new IOException();
                    File.Delete(to);
                }
                else if (stage == "undo")
                {
                    if (source == proof && target == null) return;
                    if (source != null || target != proof) throw new IOException();
                    File.Move(to, from);
                }
                else if (source != null || target != proof)
                {
                    if (source != proof || target != null) throw new IOException();
                    File.Move(from, to);
                }
            });
            // Without a file move, removal can retire the choice through its installation ID.
            // A recorded move must still be verified or recovered using the original profile.
            if (!usedProfile && proof != null) throw new UnauthorizedAccessException();
        }
    }
}
