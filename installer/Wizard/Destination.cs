using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using WixToolset.Dtf.WindowsInstaller;

internal static class Destination
{
    private const string InstallKey = @"Software\opssh\Installer";
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfoEx(string product, string sid, int context, string property, StringBuilder result, ref uint length);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiEnumRelatedProducts(string upgrade, uint reserved, uint index, StringBuilder product);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    private static string ProductInfo(string product, SecurityIdentifier user, int context, string property)
    {
        if (String.IsNullOrEmpty(product)) return null;
        var value = new StringBuilder(1024);
        uint length = (uint)value.Capacity;
        uint result = MsiGetProductInfoEx(product, context == 4 ? null : user.Value, context, property, value, ref length);
        if (result == 1605 || result == 1608) return null;
        if (result != 0) throw new InvalidOperationException("Cannot inspect the registered product.");
        return value.ToString();
    }

    private static int Context(string product, SecurityIdentifier user)
    {
        bool service = user.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            user.IsWellKnown(WellKnownSidType.LocalServiceSid) || user.IsWellKnown(WellKnownSidType.NetworkServiceSid);
        int found = 0;
        foreach (int context in new[] { 1, 2, 4 })
        {
            // Service identities are not supported per-user installation owners.
            if (context != 4 && service) continue;
            if (ProductInfo(product, user, context, "State") != "5") continue;
            if (found != 0) return -1;
            found = context;
        }
        return found;
    }

    internal static string Default(Session session, bool machine)
    {
        // After per-user costing, MSI redirects ProgramFiles64Folder to the user's Programs folder.
        // The x64 wizard must resolve the machine location independently when the scope changes.
        string parent = machine ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) : session["LocalAppDataFolder"];
        if (String.IsNullOrEmpty(parent))
        {
            if (machine) throw new InvalidOperationException("The 64-bit Program Files folder is unavailable.");
            parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
        return (machine ? Path.Combine(parent, "opssh") : Path.Combine(parent, "Programs", "opssh")) + Path.DirectorySeparatorChar;
    }

    internal static bool Initialize(Session session)
    {
        string product = session["ProductCode"];
        string sid = session["UserSID"];
        if (String.IsNullOrEmpty(sid))
            using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
        var user = new SecurityIdentifier(sid);
        int context = Context(product, user);
        if (context < 0) return false;
        if (context == 0 && String.IsNullOrEmpty(session["Installed"]) &&
            String.IsNullOrEmpty(session["REMOVE"]) && String.IsNullOrEmpty(session["REINSTALL"]))
        {
            var related = new StringBuilder(39);
            for (uint i = 0; i < 32 && MsiEnumRelatedProducts(session["UpgradeCode"], 0, i, related) == 0; i++)
            {
                context = Context(related.ToString(), user);
                if (context < 0) return false;
                if (context != 0) { product = related.ToString(); session["OpsshRelated"] = "1"; break; }
            }
        }
        bool machine = context != 0 ? context == 4 :
            session["ALLUSERS"] == "1" || (session["ALLUSERS"] == "2" && session["MSIINSTALLPERUSER"] != "1");
        session["OpsshScope"] = session["OpsshLastScope"] = machine ? "machine" : "user";
        if (context != 0)
        {
            session["ALLUSERS"] = machine ? "1" : "";
            session["MSIINSTALLPERUSER"] = machine ? "" : "1";
        }

        string directory = session["OPSSHINSTALLDIR"];
        string language = session["OPSSHLANGUAGE"];
        Guid instance = Guid.Empty;
        if (context != 0)
        {
            string installed = ProductInfo(product, user, context, "InstallLocation");
            using (var root = RegistryKey.OpenBaseKey(machine ? RegistryHive.LocalMachine : RegistryHive.Users, RegistryView.Registry64))
            using (var key = root.OpenSubKey(machine ? InstallKey : user.Value + "\\" + InstallKey))
            {
                if (key != null)
                {
                    if (String.IsNullOrEmpty(installed)) installed = key.GetValue("InstallDirectory") as string;
                    if (String.IsNullOrEmpty(language)) language = key.GetValue("Language") as string;
                    string savedRoot = key.GetValue("InstallDirectory") as string;
                    if (!String.IsNullOrEmpty(installed) && !String.IsNullOrEmpty(savedRoot) &&
                        String.Equals(installed.TrimEnd('\\'), savedRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        Guid.TryParseExact(key.GetValue("Instance") as string, "N", out instance);
                }
            }
            if (!String.IsNullOrEmpty(installed)) directory = installed;
        }
        if (String.IsNullOrEmpty(directory)) directory = Default(session, machine);
        // The execute sequence generates this value itself, also for unattended installs.
        // A repair or major upgrade follows the original installation's lifetime.
        session["OpsshInstance"] = (instance == Guid.Empty ? Guid.NewGuid() : instance).ToString("N");
        session["OpsshPreviousInstance"] = instance == Guid.Empty ? "" : instance.ToString("N");
        session["OPSSHINSTALLDIR"] = directory;
        if (language != "en-US" && language != "zh-CN") language = session["OpsshWindowsLanguage"];
        if (language != "en-US" && language != "zh-CN") language = WizardText.WindowsUsesChinese() ? "zh-CN" : "en-US";
        session["OPSSHLANGUAGE"] = language;
        return true;
    }

    private static bool Within(string path, string root)
    {
        if (String.IsNullOrEmpty(root)) return false;
        root = root.TrimEnd('\\');
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrustedOwner(SecurityIdentifier sid)
    {
        return sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
               sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
               sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller
    }

    private static bool ProtectedDirectory(DirectoryInfo directory, bool content)
    {
        var acl = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (!TrustedOwner((SecurityIdentifier)acl.GetOwner(typeof(SecurityIdentifier)))) return false;
        long dangerous = (long)(FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes) |
            0x10000000L | 0x40000000L; // GENERIC_ALL and GENERIC_WRITE
        if (content) dangerous |= (long)(FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories);
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            if (((long)rule.FileSystemRights & dangerous) != 0 && !TrustedOwner((SecurityIdentifier)rule.IdentityReference)) return false;
        }
        return true;
    }

    internal static string Validate(string value, bool machine, bool checkWrite)
    {
        try
        {
            if (String.IsNullOrEmpty(value) || value.Length > 240 || value.Length < 4 ||
                value[1] != ':' || value[2] != '\\' || !Char.IsLetter(value[0])) return "directoryError";
            string path = value.TrimEnd('\\');
            if (!String.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase) ||
                path.Length <= 3 || new DriveInfo(Path.GetPathRoot(path)).DriveType != DriveType.Fixed) return "directoryError";
            foreach (string part in path.Substring(3).Split('\\'))
            {
                if (part.Length == 0 || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "directoryError";
            }
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string profiles = Path.GetDirectoryName(profile);
            if (Within(path, windows) || (machine && (Within(path, profiles) || Within(path, profile))))
                return machine ? "machineDirectory" : "protectedDirectory";
            if (!machine && (Within(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
                             Within(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86))))
                return "protectedDirectory";
            if (machine && (String.Equals(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase) ||
                            String.Equals(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), StringComparison.OrdinalIgnoreCase)))
                return "machineDirectory";
            var target = new DirectoryInfo(path);
            DirectoryInfo existing = null;
            for (var current = target; current != null; current = current.Parent)
            {
                System.IO.FileAttributes attributes;
                try { attributes = File.GetAttributes(current.FullName); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((attributes & System.IO.FileAttributes.Directory) == 0 ||
                    (attributes & System.IO.FileAttributes.ReparsePoint) != 0) return "directoryError";
                if (machine && !ProtectedDirectory(current, existing == null)) return "machineDirectory";
                if (existing == null) existing = current;
            }
            if (existing == null) return "directoryError";
            if (!machine && checkWrite)
            {
                // Request FILE_ADD_FILE or FILE_ADD_SUBDIRECTORY from the filesystem without creating a probe file.
                uint access = existing.FullName == target.FullName ? 2u : 4u;
                using (var directory = CreateFile(existing.FullName, access, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
                    if (directory.IsInvalid) return "protectedDirectory";
            }
            return null;
        }
        catch (ArgumentException) { return "directoryError"; }
        catch (IOException) { return "directoryError"; }
        catch (NotSupportedException) { return "directoryError"; }
        catch (UnauthorizedAccessException) { return machine ? "machineDirectory" : "protectedDirectory"; }
        catch (SecurityException) { return machine ? "machineDirectory" : "protectedDirectory"; }
    }
}
