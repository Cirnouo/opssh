using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using WixToolset.Dtf.WindowsInstaller;

internal sealed class InstalledProduct
{
    internal string Root, ProductCode, UserSid, InstallId;
    internal bool Machine;
    private int installContext;
    private string cachedPackage;
    internal string CachedPackage { get { return cachedPackage; } }

    [DllImport("msi.dll", CharSet=CharSet.Unicode)]
    private static extern uint MsiGetProductInfoEx(string product, string sid, int context, string property, StringBuilder value, ref uint length);
    [DllImport("msi.dll", CharSet=CharSet.Unicode)]
    private static extern uint MsiEnumRelatedProducts(string upgrade, uint reserved, uint index, StringBuilder product);

    private static string Read(string product, string sid, int context, string property)
    {
        var value = new StringBuilder(1024);
        uint length = (uint)value.Capacity;
        uint result = MsiGetProductInfoEx(product, sid, context, property, value, ref length);
        if (result == 1605 || result == 1608) return null;
        if (result != 0) throw new InvalidOperationException("Cannot inspect the registered product.");
        return value.ToString();
    }

    internal static InstalledProduct Resolve(Session session)
    {
        return ResolveCode(session, session["ProductCode"], true);
    }

    internal static InstalledProduct ForRepair(Session session)
    {
        return ResolveCode(session, session["ProductCode"], false);
    }

    internal static InstalledProduct Related(Session session)
    {
        string detected = session["WIX_UPGRADE_DETECTED"];
        if (String.IsNullOrEmpty(detected)) return null;
        var products = detected.Split(';');
        if (products.Length != 1) throw new InvalidDataException("Ambiguous previous installation.");
        var actual = new StringBuilder(39);
        for (uint i = 0; i < 32 && MsiEnumRelatedProducts(session["UpgradeCode"], 0, i, actual) == 0; i++)
            if (String.Equals(actual.ToString(), products[0], StringComparison.OrdinalIgnoreCase))
                return ResolveCode(session, products[0], false);
        throw new InvalidDataException("The previous product is outside this upgrade family.");
    }

    internal static InstalledProduct ForInteractiveRollback(Session session)
    {
        string current = session["ProductCode"];
        var found = new StringBuilder(39);
        string previous = null;
        for (uint i = 0; i < 32 && MsiEnumRelatedProducts(session["UpgradeCode"], 0, i, found) == 0; i++)
        {
            if (String.Equals(current, found.ToString(), StringComparison.OrdinalIgnoreCase)) return ResolveCode(session, current, false);
            if (previous != null) return null;
            previous = found.ToString();
        }
        return previous == null ? null : ResolveCode(session, previous, false);
    }

    internal bool StillRegistered()
    {
        string account = Machine ? null : UserSid;
        if (Read(ProductCode, account, installContext, "State") != "5") return false;
        string location = Read(ProductCode, account, installContext, "InstallLocation");
        if (!String.IsNullOrEmpty(location)) return String.Equals(location.TrimEnd('\\'), Root, StringComparison.OrdinalIgnoreCase);
        return !String.IsNullOrEmpty(cachedPackage) && String.Equals(cachedPackage,
            Read(ProductCode, account, installContext, "LocalPackage"), StringComparison.OrdinalIgnoreCase);
    }

    private static string Scalar(Database database, string query)
    {
        using (var view = database.OpenView(query))
        {
            view.Execute();
            using (var row = view.Fetch()) return row == null ? null : row.GetString(1);
        }
    }

    internal bool HasLegacyProcessGuard()
    {
        using (var db = new Database(cachedPackage, DatabaseOpenMode.ReadOnly))
            return Scalar(db, "SELECT `Action` FROM `CustomAction` WHERE `Action` = 'OpsshInUse' AND `Type` = 19") != null &&
                Scalar(db, "SELECT `Condition` FROM `InstallExecuteSequence` WHERE `Action` = 'OpsshInUse'") ==
                    "OpsshTrayRunning OR OpsshCoreRunning OR OpsshHelperRunning";
    }

    // Read the installed MSI's file list. A matching DLL basename elsewhere on
    // the machine never becomes a Restart Manager resource for this package.
    internal static string[] PayloadFiles(string root, string package)
    {
        var dirs = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var components = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<string>();
        using (var db = new Database(package, DatabaseOpenMode.ReadOnly))
        {
            using (var v = db.OpenView("SELECT * FROM `Directory`"))
            {
                v.Execute();
                Record r;
                while ((r = v.Fetch()) != null) using (r)
                {
                    if (dirs.Count >= 2048) throw new InvalidDataException();
                    dirs.Add(r.GetString(1), new[] { r.GetString(2), r.GetString(3) });
                }
            }
            using (var v = db.OpenView("SELECT `Component`, `Directory_` FROM `Component`"))
            {
                v.Execute();
                Record r;
                while ((r = v.Fetch()) != null) using (r)
                {
                    if (components.Count >= 8192) throw new InvalidDataException();
                    components.Add(r.GetString(1), r.GetString(2));
                }
            }
            using (var v = db.OpenView("SELECT `Component_`, `FileName` FROM `File`"))
            {
                v.Execute();
                Record r;
                while ((r = v.Fetch()) != null) using (r)
                {
                    if (files.Count >= 8192) throw new InvalidDataException();
                    var parts = new Stack<string>();
                    parts.Push(TargetName(r.GetString(2)));
                    string dir = components[r.GetString(1)];
                    int depth = 0;
                    while (dir != "OPSSHINSTALLDIR" && dir != "OpsshInstallDir")
                    {
                        string[] row;
                        if (++depth > 32 || !dirs.TryGetValue(dir, out row)) throw new InvalidDataException();
                        string name = TargetName(row[1].Split(':')[0]);
                        if (name != ".") parts.Push(name);
                        dir = row[0];
                    }
                    string path = root;
                    foreach (string part in parts) path = Path.Combine(path, part);
                    files.Add(path);
                }
            }
        }
        return files.ToArray();
    }

    private static string TargetName(string value)
    {
        int separator = value.IndexOf('|');
        string name = separator < 0 ? value : value.Substring(separator + 1);
        if (String.IsNullOrEmpty(name) || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException();
        return name;
    }

    private static string LegacyDirectory(Session session, string product, string sid, int context)
    {
        if (context == 4) return null;
        string cached = Read(product, sid, context, "LocalPackage");
        if (String.IsNullOrEmpty(cached)) return null;
        using (var db = new Database(cached, DatabaseOpenMode.ReadOnly))
        {
            // Earlier per-user packages used a private unconditional type-51 directory setter.
            // Read its actual installed package, without invoking any of its actions.
            if (!String.Equals(Scalar(db, "SELECT `Value` FROM `Property` WHERE `Property` = 'UpgradeCode'"),
                    session["UpgradeCode"], StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(Scalar(db, "SELECT `Value` FROM `Property` WHERE `Property` = 'ProductCode'"),
                    product, StringComparison.OrdinalIgnoreCase) ||
                Scalar(db, "SELECT `Target` FROM `CustomAction` WHERE `Source` = 'OpsshInstallDir' AND `Type` = 51") !=
                    @"[LocalAppDataFolder]Programs\opssh\") return null;
        }
        string local = session["LocalAppDataFolder"];
        if (String.IsNullOrEmpty(local)) local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return String.IsNullOrEmpty(local) ? null : Path.Combine(local, "Programs", "opssh");
    }

    private static InstalledProduct ResolveCode(Session session, string productCode, bool needInstallId)
    {
        Guid product;
        if (!Guid.TryParseExact(productCode, "B", out product)) throw new InvalidDataException();
        string code = product.ToString("B").ToUpperInvariant();
        string sid = session["UserSID"];
        if (String.IsNullOrEmpty(sid))
            using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
        if (new SecurityIdentifier(sid).Value != sid) throw new InvalidDataException();
        // A caller-supplied target directory or ALLUSERS must never select the receipt.
        int found = 0;
        string root = null;
        foreach (int context in new[] { 1, 2, 4 })
        {
            if (context != 4 && (sid == "S-1-5-18" || sid == "S-1-5-19" || sid == "S-1-5-20")) continue;
            string account = context == 4 ? null : sid;
            if (Read(code, account, context, "State") != "5") continue;
            if (found != 0 || !String.Equals(Read(code, account, context, "InstalledProductName"), "opssh", StringComparison.Ordinal))
                throw new InvalidDataException("Ambiguous registered product.");
            root = Read(code, account, context, "InstallLocation");
            if (String.IsNullOrEmpty(root)) root = LegacyDirectory(session, code, sid, context);
            found = context;
        }
        if (found == 0 || String.IsNullOrEmpty(root) || root.Length > 241 ||
            root.Length < 4 || root[1] != ':' || root[2] != '\\') throw new InvalidDataException("Missing registered installation.");
        root = root.TrimEnd('\\');
        if (!String.Equals(Path.GetFullPath(root), root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid registered installation.");
        return new InstalledProduct { Root = root, ProductCode = code, UserSid = sid, Machine = found == 4, installContext = found,
            cachedPackage = Read(code, found == 4 ? null : sid, found, "LocalPackage"),
            // A missing payload can still be repaired or unregistered. A zero
            // fingerprint cannot authorize touching a machine ownership record.
            InstallId = !needInstallId ? null : Directory.Exists(root) ? MaintenanceImage.InstallationId(root) : new string('0', 64) };
    }

    internal MaintenanceRequest Request(string nonce)
    {
        return MaintenanceRequest.Parse(ProductCode + (Machine ? " machine " : " user ") + UserSid + " " + nonce + " " + InstallId);
    }
}
