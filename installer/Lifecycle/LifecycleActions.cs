using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using WixToolset.Dtf.WindowsInstaller;
using Opssh.Installation;

public static class LifecycleActions
{
    [DllImport("advapi32.dll", SetLastError=true)]
    private static extern bool GetTokenInformation(IntPtr token, int information, out int value, int length, out int size);

    private static bool Elevated()
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            int value, size;
            return GetTokenInformation(identity.Token, 20, out value, sizeof(int), out size) && value != 0;
        }
    }

    private static void Effect(Session session, string code)
    {
        using (var record = new Record(2))
        {
            record.SetString(0, "[1] [2]");
            record.SetString(1, "opssh.lifecycle.v1");
            record.SetString(2, code);
            session.Message(InstallMessage.ActionData, record);
        }
    }

    private static bool Skipped(int status) { return status == 10 || status == 12; }

    private static ActionResult Explain(Session session, string message)
    {
        using (var error = new Record(0))
        {
            error.SetString(0, message);
            session.Message(InstallMessage.Error, error);
        }
        return ActionResult.Failure;
    }

    private static ActionResult FilesInUse(Session session, string language)
    {
        return Explain(session, language == "zh-CN"
            ? "另一个进程正在使用此次安装的 opssh 文件。请释放文件后重试。"
            : "Another process is using files from this opssh installation. Release those files and retry.");
    }

    private static int Inspect(InstalledProduct product, string nonce)
    {
        using (var helper = MaintenanceImage.Open(MaintenanceImage.BundledPath))
            return product.Request(nonce).Run(helper, "inspect");
    }

    [CustomAction]
    public static ActionResult InspectRemoval(Session session)
    {
        try
        {
            var product = InstalledProduct.Resolve(session);
            int status = Inspect(product, Guid.NewGuid().ToString("N"));
            if (status != 0 && !Skipped(status)) return ActionResult.Failure;
            session["OpsshOwnsDefault"] = status == 0 ? "1" : "";
            session["OpsshRestoreRequired"] = status == 0 ? "1" : "";
            session["OpsshScope"] = product.Machine ? "machine" : "user";
            session["OpsshRestoreNotice"] = session[status == 0 ? "TrestoreNotice" : "TotherNotice"];
            return ActionResult.Success;
        }
        catch (Exception) { return ActionResult.Failure; }
    }

    [CustomAction]
    public static ActionResult AuthorizeUserRestore(Session session)
    {
        session["OpsshRestoreDecision"] = "failed";
        session["OPSSHRESTORECAPABILITY"] = "";
        try
        {
            var product = InstalledProduct.Resolve(session);
            if (product.Machine) return ActionResult.Success;
            string nonce = Guid.NewGuid().ToString("N");
            int status = Inspect(product, nonce);
            if (Skipped(status) || (status == 0 && session["OpsshUiElevated"] == "1"))
            {
                session["OpsshRestoreDecision"] = "approved";
                return ActionResult.Success;
            }
            if (status != 0) return ActionResult.Success;
            using (var handoff = new ConsentHandoff(session["OpsshWizardSession"], true))
            {
                handoff.Write(product.Request(nonce), MaintenanceImage.BundledPath);
                if (!handoff.Request(nonce)) return ActionResult.Success;
                if (handoff.Decision == 1 && handoff.Broker > 0)
                {
                    session["OPSSHRESTORECAPABILITY"] = nonce + "." + handoff.Broker.ToString(CultureInfo.InvariantCulture);
                    session["OpsshRestoreDecision"] = "approved";
                }
                else if (handoff.Decision == 2) session["OpsshRestoreDecision"] = "canceled";
            }
        }
        catch (Exception) { }
        // A declined UAC request stays a wizard decision. The Remove control chooses its result page.
        return ActionResult.Success;
    }

    private static void SetData(Session session, string id, CustomActionData data)
    {
        session[id] = data.ToString();
    }

    private static void Schedule(Session session, string id, CustomActionData data)
    {
        session["OpsshPlan" + id] = "1";
        foreach (string stage in new[] { "Apply", "Undo", "Commit", "Cleanup" })
            SetData(session, "Opssh" + stage + id, data);
    }

    [CustomAction]
    public static ActionResult PlanLifecycle(Session session)
    {
        try
        {
            if (!String.IsNullOrEmpty(session["UPGRADINGPRODUCTCODE"])) return ActionResult.Success;
            bool remove = String.Equals(session["REMOVE"], "ALL", StringComparison.OrdinalIgnoreCase);
            bool machine = session["ALLUSERS"] == "1";
            string nonce = Guid.NewGuid().ToString("N");
            var data = new CustomActionData();
            string root = session["OPSSHINSTALLDIR"];
            string sid = session["UserSID"];
            string cache = null;
            bool registered = false;
            if (remove)
            {
                var product = InstalledProduct.Resolve(session);
                machine = product.Machine;
                root = product.Root;
                sid = product.UserSid;
                cache = product.CachedPackage;
                registered = true;
                // Refuse pre-existing conflicts before MSI opens the removal transaction.
                if (InstalledProcesses.HasDeleteSharingConflict(InstalledProduct.PayloadFiles(root, cache)))
                    return FilesInUse(session, session["OPSSHLANGUAGE"]);
                int broker = 0;
                string cap = session["OPSSHRESTORECAPABILITY"];
                if (!machine && !String.IsNullOrEmpty(cap))
                {
                    string[] parts = cap.Split('.');
                    if (parts.Length != 2 || !MaintenanceRequest.Hex(parts[0], 32) ||
                        !Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out broker) || broker <= 0)
                        return ActionResult.Failure;
                    nonce = parts[0];
                }
                var request = product.Request(nonce);
                int relation = Inspect(product, nonce);
                if (relation != 0 && !Skipped(relation)) return ActionResult.Failure;
                if (!machine && relation == 0 && broker == 0 && !Elevated())
                    return ActionResult.Failure;
                data.Add("binding", request.Arguments);
                data.Add("broker", broker.ToString(CultureInfo.InvariantCulture));
                data.Add("claim", relation == 0 ? "1" : "0");
            }
            else if (!String.IsNullOrEmpty(session["Installed"]))
            {
                var product = InstalledProduct.ForRepair(session);
                root = product.Root; sid = product.UserSid; machine = product.Machine; registered = true;
                cache = product.CachedPackage;
            }
            else
            {
                var previous = InstalledProduct.Related(session);
                if (previous != null)
                {
                    root = previous.Root; sid = previous.UserSid; registered = true;
                    cache = previous.CachedPackage;
                    if (previous.HasLegacyProcessGuard() && InstalledProcesses.OtherCopyRunning(root))
                        return Explain(session, session["OPSSHLANGUAGE"] == "zh-CN"
                            ? "旧版 opssh 安装程序要求关闭所有正在运行的 opssh 副本。请退出另一个副本，然后重试升级。"
                            : "The previous opssh installer requires every running copy of opssh to close. Quit the other copy, then retry the upgrade.");
                }
            }
            if (!remove && !machine && !registered) return ActionResult.Success;
            if (String.IsNullOrEmpty(root) || root.Length > 241) return ActionResult.Failure;
            if (String.IsNullOrEmpty(sid)) using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
            if (new SecurityIdentifier(sid).Value != sid) return ActionResult.Failure;
            data.Add("launcher", Path.Combine(root, "opssh.exe"));
            data.Add("nonce", nonce);
            data.Add("operation", remove ? "remove" : "install");
            data.Add("sid", sid);
            data.Add("registered", registered ? "1" : "0");
            if (registered) data.Add("cache", cache);
            data.Add("language", session["OPSSHLANGUAGE"]);
            string previousInstance = session["OpsshPreviousInstance"];
            data.Add("instance", remove ? previousInstance : session["OpsshInstance"]);
            data.Add("legacy", !remove && registered && String.IsNullOrEmpty(previousInstance) ? "1" : "0");
            if (remove && !String.IsNullOrEmpty(previousInstance) && NotificationRetirement.Registered(sid, previousInstance))
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    if (identity.User != null && identity.User.Value == sid && !Elevated())
                        session["OpsshRemoveNotifications"] = "1";
                    else
                    {
                        var cleanup = new CustomActionData();
                        cleanup.Add("root", root);
                        cleanup.Add("instance", previousInstance);
                        cleanup.Add("sid", sid);
                        cleanup.Add("language", session["OPSSHLANGUAGE"]);
                        SetData(session, "OpsshRetireLinkedNotifications", cleanup);
                        session["OpsshRemoveLinkedNotifications"] = "1";
                    }
                }
            }
            string scope = machine ? "Machine" : "User";
            data.Add("role", scope);
            Schedule(session, scope, data);
            if (remove && machine && sid != "S-1-5-18" && sid != "S-1-5-19" && sid != "S-1-5-20")
            {
                data["role"] = "OriginalUser";
                Schedule(session, "OriginalUser", data);
            }
            return ActionResult.Success;
        }
        catch (Exception) { return ActionResult.Failure; }
    }

    [CustomAction]
    public static ActionResult RetireLinkedNotifications(Session session)
    {
        var data = session.CustomActionData;
        try
        {
            if (NotificationRetirement.Registered(data["sid"], data["instance"]))
                NotificationRetirement.Run(data["root"], data["instance"], data["sid"]);
            return ActionResult.Success;
        }
        catch (Exception)
        {
            return Explain(session, data["language"] == "zh-CN"
                ? "无法为原 Windows 用户注销 opssh 通知。请登录该账户，从“已安装的应用”以普通权限重试卸载。如果程序文件缺失，请先修复安装。"
                : "Setup could not remove notifications for the original Windows user. Sign in to that account and retry from Installed apps without elevation. Repair first if the program files are missing.");
        }
    }

    private static ActionResult Service(Session session, CustomActionData data, string stage)
    {
        var request = MaintenanceRequest.Parse(data["binding"]);
        int broker;
        if (!Int32.TryParse(data["broker"], NumberStyles.None, CultureInfo.InvariantCulture, out broker) || broker < 0)
            return ActionResult.Failure;
        request.Broker = broker;
        using (var image = MaintenanceImage.Open(MaintenanceImage.BundledPath))
        {
            if (stage == "prepare")
            {
                int current = request.Run(image, "inspect");
                if (Skipped(current)) { Effect(session, "other-owner"); return ActionResult.Success; }
                if (current != 0) { Effect(session, "restore-failed"); return ActionResult.Failure; }
            }
            // An unprivileged per-user transaction can inspect. Its machine mutation
            // requires either the same previously consented broker or an existing elevated token.
            if (request.Broker == 0 && request.Scope == "user" && !Elevated())
                return data["claim"] == "0" && stage != "prepare" ? ActionResult.Success : ActionResult.Failure;
            int code = request.Run(image, stage);
            if (stage == "cleanup") return code == 0 || Skipped(code) ? ActionResult.Success : ActionResult.Failure;
            if (Skipped(code))
            {
                if (stage == "rollback" && code == 12 && data["claim"] == "1") return ActionResult.Failure;
                if (stage != "commit") Effect(session, "other-owner");
                return ActionResult.Success;
            }
            if (code != 0 && code != 11)
            {
                // A confirmed release is visible to inspection as unowned even when the
                // commit reply was lost. Its protected prior snapshot survives until cleanup.
                if (stage == "commit" && Skipped(request.Run(image, "inspect"))) return ActionResult.Success;
                Effect(session, stage == "rollback" ? "rollback-incomplete" : "restore-failed");
                return ActionResult.Failure;
            }
            if (stage == "prepare") Effect(session, code == 11 ? "service-absent" : "restore-running");
        }
        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult Apply(Session session)
    {
        try
        {
            var data = session.CustomActionData;
            bool remove = data["operation"] == "remove";
            bool machine = data["role"] == "Machine";
            if (data["role"] != "OriginalUser")
            {
                if (data["registered"] == "1")
                {
                    Effect(session, "before-stop");
                    string root = Path.GetDirectoryName(data["launcher"]);
                    bool closedTray = InstalledProcesses.StopAndWait(root);
                    if (!InstalledProcesses.CanReplaceFiles(root, InstalledProduct.PayloadFiles(root, data["cache"]), false))
                        return FilesInUse(session, data["language"]);
                    if (closedTray) Effect(session, "closed-running-tray");
                    Effect(session, "stopped");
                }
                if (remove)
                {
                    var prepared = Service(session, data, "prepare");
                    if (prepared != ActionResult.Success) return prepared;
                }
            }
            if (remove || machine || data["registered"] == "1")
            {
                InstallIntegrations.Apply(data["nonce"], data["launcher"], machine, remove, data["sid"],
                    data["instance"], data["legacy"] == "1");
                if (remove || machine) Effect(session, remove ? "removed-integrations" : "startup-folder");
            }
            return ActionResult.Success;
        }
        catch (InstallCanceledException) { return ActionResult.UserExit; }
        catch (Exception) { return ActionResult.Failure; }
    }

    [CustomAction]
    public static ActionResult Undo(Session session)
    {
        try
        {
            var data = session.CustomActionData;
            bool machine = data["role"] == "Machine";
            bool remove = data["operation"] == "remove";
            bool recovered = true;
            try { if (remove || machine || data["registered"] == "1") InstallIntegrations.Rollback(data["nonce"], data["launcher"], machine, data["sid"]); }
            catch (Exception) { recovered = false; }
            if (remove && data["role"] != "OriginalUser") recovered &= Service(session, data, "rollback") == ActionResult.Success;
            if (!recovered) Effect(session, "rollback-incomplete");
            return recovered ? ActionResult.Success : ActionResult.Failure;
        }
        catch (Exception) { return ActionResult.Failure; }
    }

    [CustomAction]
    public static ActionResult Commit(Session session)
    {
        try
        {
            var data = session.CustomActionData;
            bool machine = data["role"] == "Machine";
            bool remove = data["operation"] == "remove";
            // All roles keep their snapshots until every checked commit has finished.
            // OriginalUser verifies first. Only one of Machine and User can own the
            // final service decision, and nothing fallible follows it in this action.
            if (remove || machine || data["registered"] == "1")
                InstallIntegrations.VerifyCommit(data["nonce"], data["launcher"], machine, data["sid"]);
            if (remove && data["role"] != "OriginalUser") return Service(session, data, "commit");
            return ActionResult.Success;
        }
        catch (Exception) { return ActionResult.Failure; }
    }

    [CustomAction]
    public static ActionResult Cleanup(Session session)
    {
        try
        {
            var data = session.CustomActionData;
            if (data["operation"] == "remove" && data["role"] != "OriginalUser" && data["claim"] == "1")
            {
                bool cleaned;
                try { cleaned = Service(session, data, "cleanup") == ActionResult.Success; }
                catch (Exception) { cleaned = false; }
                if (!cleaned) session.Log("The confirmed machine release remains recorded.");
            }
            InstallIntegrations.Cleanup(data["nonce"], data["launcher"], data["role"] == "Machine", data["sid"]);
        }
        catch (Exception)
        {
            session.Log("Committed opssh integration cleanup remains pending for a subsequent maintenance operation.");
        }
        return ActionResult.Success;
    }
}
