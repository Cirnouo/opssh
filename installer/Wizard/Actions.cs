using System;
using System.Globalization;
using WixToolset.Dtf.WindowsInstaller;

public static class WizardActions
{
    private static ActionResult Signal(Session session, string value)
    {
        using (var record = new Record(2))
        {
            record.SetString(0, "[1] [2]");
            record.SetString(1, "opssh.wizard.v1");
            record.SetString(2, value);
            try
            {
                if (session.Message(InstallMessage.ActionData, record) != MessageResult.Abort)
                    return ActionResult.Success;
                session.Log("opssh.wizard.v1 progress-view-unavailable");
                return ActionResult.Failure;
            }
            catch (InstallCanceledException) { return ActionResult.UserExit; }
        }
    }

    [CustomAction]
    public static ActionResult BeginProgress(Session session)
    {
        ActionResult result = Signal(session, session["CustomActionData"]);
        return result == ActionResult.Success ? Signal(session, "begin") : result;
    }
    [CustomAction] public static ActionResult EndProgress(Session session) { return Signal(session, "end"); }
    [CustomAction] public static ActionResult RollbackProgress(Session session) { return Signal(session, "rollback"); }

    [CustomAction]
    public static ActionResult PrepareProgress(Session session)
    {
        string operation = String.Equals(session["REMOVE"], "ALL", StringComparison.OrdinalIgnoreCase) ? "remove" :
            String.IsNullOrEmpty(session["REINSTALL"]) ? "install" : "repair";
        session["OpsshBeginProgress"] = operation + (session["OPSSHLANGUAGE"] == "zh-CN" ? "-zh" : "-en");
        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult InitializeDirectory(Session session)
    {
        return Destination.Initialize(session) ? ActionResult.Success : ActionResult.Failure;
    }

    [CustomAction]
    public static ActionResult ChooseScope(Session session)
    {
        string scope = session["OpsshScope"];
        if (scope != "user" && scope != "machine") return ActionResult.Failure;
        string previous = session["OpsshLastScope"];
        if (previous != scope)
        {
            session[previous == "machine" ? "OpsshMachinePath" : "OpsshUserPath"] = session["OPSSHINSTALLDIR"];
            string remembered = session[scope == "machine" ? "OpsshMachinePath" : "OpsshUserPath"];
            session["OPSSHINSTALLDIR"] = String.IsNullOrEmpty(remembered) ? Destination.Default(session, scope == "machine") : remembered;
        }
        session["ALLUSERS"] = scope == "machine" ? "1" : "";
        session["MSIINSTALLPERUSER"] = scope == "machine" ? "" : "1";
        session["OpsshLastScope"] = scope;
        session["OpsshScopeLabel"] = Strings(session)[scope];
        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult CheckDirectory(Session session)
    {
        string error = Destination.Validate(session["OPSSHINSTALLDIR"], session["OpsshScope"] == "machine", true);
        session["OpsshValidDirectory"] = error == null ? "1" : "";
        session["OpsshDirectoryMessage"] = error == null ? "" : Strings(session)[error];
        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult RequireDirectory(Session session)
    {
        bool machine = session["ALLUSERS"] == "1";
        string error = Destination.Validate(session["OPSSHINSTALLDIR"], machine, !machine);
        if (error == null) return ActionResult.Success;
        using (var record = new Record(0))
        {
            record.SetString(0, Strings(session)[error]);
            session.Message(InstallMessage.Error, record);
        }
        return ActionResult.Failure;
    }

    private static WizardText Strings(Session session)
    {
        return new WizardText(session["OPSSHLANGUAGE"] == "zh-CN");
    }

    [CustomAction]
    public static ActionResult InitializeWizard(Session session)
    {
        Guid id;
        if (!Guid.TryParseExact(session["OpsshWizardSession"], "N", out id)) return ActionResult.Failure;
        bool installed = !String.IsNullOrEmpty(session["Installed"]);
        bool repair = installed && !String.IsNullOrEmpty(session["REINSTALL"]);
        if (installed && !repair) session["OPSSHLANGUAGE"] = session["OpsshWindowsLanguage"];
        session["OpsshOperation"] = installed ? (repair ? "repair" : "remove") : "install";
        if (!installed)
        {
            var en = new WizardText(false);
            var zh = new WizardText(true);
            foreach (string key in new[] { "languageHeading", "languageIntro", "languageField", "languageHint", "WixUIBack", "WixUINext", "WixUICancel" })
            {
                session["OpsshEnglish" + key] = en[key];
                session["OpsshChinese" + key] = zh[key];
            }
        }
        if (!installed && String.IsNullOrEmpty(session["WIX_UPGRADE_DETECTED"]) && String.IsNullOrEmpty(session["OpsshRelated"]))
            session["OpsshFreshInstall"] = "1";
        return ChooseLanguage(session);
    }

    [CustomAction]
    public static ActionResult ChooseLanguage(Session session)
    {
        WizardText strings = Strings(session);
        foreach (string key in strings.Keys)
            session["T" + key] = strings[key].Replace("[LogonUser]", session["LogonUser"]);
        string operation = session["OpsshOperation"];
        bool remove = operation == "remove";
        session["OpsshSuccessTitle"] = strings[remove ? "removed" : operation == "repair" ? "RepairDone" : "ExitDialogTitle"];
        session["OpsshCancelTitle"] = strings[remove ? "removeCanceled" : "installCanceled"];
        session["OpsshFailureTitle"] = strings[remove ? "removeFailed" : "installFailed"];
        session["OpsshRestoreNotice"] = strings[session["OpsshOwnsDefault"] == "1" ? "restoreNotice" : "otherNotice"];
        session["OpsshResultDetail"] = remove ? strings["dataPreserved"] : session["OpsshFreshInstall"] == "1" ? strings["finishEffect"] : "";
        session["OpsshScopeLabel"] = strings[session["OpsshScope"] == "machine" ? "machine" : "user"];
        session["OpsshLogIntro"] = strings["LogIntro"];
        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult ReadHistory(Session session)
    {
        Guid id;
        if (!Guid.TryParseExact(session["OpsshWizardSession"], "N", out id)) return ActionResult.Success;
        WizardText strings = Strings(session);
        using (var shared = new WizardState(id.ToString("N"), false))
        {
            Snapshot value = shared.Read();
            if (value.ViewError != 0)
            {
                session.Log("opssh.wizard.v1 progress-view-error {0}", value.ViewError);
                session["OpsshLogIntro"] = strings["ProgressUnavailable"];
            }
            if (!value.Admitted) session["OpsshLogIntro"] = strings["BeforeExecution"];
            if (Array.IndexOf(value.History, (int)Phase.Rollback, 0, value.Count) >= 0)
                session["OpsshLogIntro"] = strings["RollbackReported"];
            if (Array.IndexOf(value.History, (int)Phase.RollbackIncomplete, 0, value.Count) >= 0)
                session["OpsshLogIntro"] = strings["partialRollback"];
            if (session["OpsshOperation"] == "remove" && value.Receipt.HasValue)
                session["OpsshResultDetail"] = strings["dataPreserved"] + "\r\n\r\n" + strings[Snapshot.TextKey(value.Receipt.Value)];
            // Temporary ListBox records are local to the client's open MSI database.
            using (var db = session.Database)
            using (var view = db.OpenView("SELECT * FROM \u0060ListBox\u0060 WHERE \u0060Property\u0060 = 'OpsshHistoryItem'"))
            {
                view.Execute();
                Record old;
                while ((old = view.Fetch()) != null) using (old) { view.Modify(ViewModifyMode.Delete, old); }
                int count = Math.Max(1, value.Count);
                for (int i = 0; i < count; i++)
                {
                    using (var row = new Record(4))
                    {
                        row.SetString(1, "OpsshHistoryItem");
                        row.SetInteger(2, i + 1);
                        row.SetString(3, (i + 1).ToString(CultureInfo.InvariantCulture));
                        string text = value.Count == 0 ? strings["NoActions"] : strings[Snapshot.TextKey((Phase)value.History[i])];
                        row.SetString(4, text);
                        view.Modify(ViewModifyMode.InsertTemporary, row);
                    }
                }
            }
        }
        return ActionResult.Success;
    }
}
