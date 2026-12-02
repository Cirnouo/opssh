#if NET
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Xml.Linq;

namespace Opssh.Installation
{
    // The machine MSI owns this folder across major upgrades. Each logon task
    // runs as its individual user at normal integrity with an interactive token.
    internal static class StartupTasks
    {
        internal const string FolderName = "opssh-51789fe4-b851-4225-8e02-b09e6e2c4696";
        private const string FolderSecurity = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200ab;;;AU)";
        private static readonly XNamespace TaskSchema = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        private static dynamic Connect()
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            service.Connect();
            return service;
        }

        private static bool Missing(Exception e)
        {
            return e.HResult == unchecked((int)0x80070002) || e.HResult == unchecked((int)0x80070003);
        }

        private static bool OwnsTask(string xml, string user, string launcher)
        {
            if (xml == null || xml.Length > 32768) return false;
            var root = XElement.Parse(xml);
            var actions = root.Element(TaskSchema + "Actions");
            var principals = root.Element(TaskSchema + "Principals");
            var triggers = root.Element(TaskSchema + "Triggers");
            if (actions == null || principals == null || triggers == null) return false;
            var allActions = new List<XElement>(actions.Elements());
            var allPrincipals = new List<XElement>(principals.Elements());
            var allTriggers = new List<XElement>(triggers.Elements());
            if (allActions.Count != 1 || allPrincipals.Count != 1 || allTriggers.Count != 1) return false;
            var action = allActions[0];
            var principal = allPrincipals[0];
            var trigger = allTriggers[0];
            if (!(action.Name == TaskSchema + "Exec" && principal.Name == TaskSchema + "Principal" &&
                trigger.Name == TaskSchema + "LogonTrigger" && String.Equals((string)action.Element(TaskSchema + "Command"), launcher, StringComparison.OrdinalIgnoreCase) &&
                String.IsNullOrEmpty((string)action.Element(TaskSchema + "Arguments")) &&
                (string)principal.Element(TaskSchema + "LogonType") == "InteractiveToken" &&
                (string)principal.Element(TaskSchema + "RunLevel") != "HighestAvailable" &&
                (string)principal.Element(TaskSchema + "UserId") == user)) return false;
            string triggerUser = (string)trigger.Element(TaskSchema + "UserId");
            if (triggerUser == user) return true;
            // Task Scheduler can serialize the logon trigger using the account's qualified name.
            try
            {
                string account = new SecurityIdentifier(user).Translate(typeof(NTAccount)).Value;
                return String.Equals(triggerUser, account, StringComparison.OrdinalIgnoreCase);
            }
            catch (IdentityNotMappedException) { return false; }
        }

        private static string Definition(string user, string launcher)
        {
            XNamespace n = TaskSchema;
            return new XElement(n + "Task", new XAttribute("version", "1.2"),
                new XElement(n + "Triggers", new XElement(n + "LogonTrigger", new XElement(n + "UserId", user))),
                new XElement(n + "Principals", new XElement(n + "Principal", new XAttribute("id", "Author"),
                    new XElement(n + "UserId", user), new XElement(n + "LogonType", "InteractiveToken"),
                    new XElement(n + "RunLevel", "LeastPrivilege"))),
                new XElement(n + "Settings", new XElement(n + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(n + "DisallowStartIfOnBatteries", false), new XElement(n + "StopIfGoingOnBatteries", false),
                    new XElement(n + "ExecutionTimeLimit", "PT0S")),
                new XElement(n + "Actions", new XAttribute("Context", "Author"),
                    new XElement(n + "Exec", new XElement(n + "Command", launcher)))).ToString(SaveOptions.DisableFormatting);
        }

        internal static bool InstallFolder()
        {
            dynamic scheduler = Connect();
            dynamic root = scheduler.GetFolder("\\");
            try { root.CreateFolder(FolderName, FolderSecurity); return true; }
            catch (Exception e) when (e.HResult == unchecked((int)0x800700B7))
            {
                // Root names can predate this installation. Reuse only the expected protected folder.
                dynamic existing = scheduler.GetFolder("\\" + FolderName);
                var acl = new RawSecurityDescriptor((string)existing.GetSecurityDescriptor(5));
                var expected = new RawSecurityDescriptor(FolderSecurity);
                // Task Scheduler can record auto-inheritance in the descriptor of a protected folder.
                acl.SetFlags(acl.ControlFlags & ~ControlFlags.DiscretionaryAclAutoInherited);
                var wanted = AccessControlSections.Owner | AccessControlSections.Access;
                if (acl.GetSddlForm(wanted) != expected.GetSddlForm(wanted)) throw new UnauthorizedAccessException();
                return false;
            }
        }

        // Returns 0 for off, 1 for on, 2 for a conflicting registration.
        internal static int Configure(string launcher, bool? enabled)
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var user = identity.User;
                if (user == null || !Path.IsPathRooted(launcher)) throw new InvalidOperationException();
                var sid = user.Value;
                dynamic scheduler = Connect();
                dynamic folder = scheduler.GetFolder("\\" + FolderName);
                dynamic task = null;
                try { task = folder.GetTask(sid); }
                catch (Exception e) when (Missing(e)) { }
                if (task != null && !OwnsTask((string)task.Xml, sid, launcher)) return 2;
                if (!enabled.HasValue) return task == null || !((bool)task.Enabled) ? 0 : 1;
                if (!enabled.Value)
                {
                    if (task != null) folder.DeleteTask(sid, 0);
                    return 0;
                }
                if (task == null)
                {
                    string security = "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;" + sid + ")";
                    task = folder.RegisterTask(sid, Definition(sid, launcher), 2, sid, null, 3, security);
                }
                else if (!((bool)task.Enabled)) task.Enabled = true;
                return (bool)task.Enabled && OwnsTask((string)task.Xml, sid, launcher) ? 1 : 2;
            }
        }

        internal static string[] Capture(string launcher)
        {
            dynamic scheduler = Connect();
            dynamic folder;
            try { folder = scheduler.GetFolder("\\" + FolderName); }
            catch (Exception e) when (Missing(e)) { return new string[0]; }
            dynamic tasks = folder.GetTasks(1);
            var owned = new List<string> { "folder" };
            int count = (int)tasks.Count;
            if (count > 4096) throw new InvalidOperationException();
            for (int i = 1; i <= count; i++)
            {
                dynamic task = tasks[i];
                string sid = task.Name;
                if (new SecurityIdentifier(sid).Value != sid || !OwnsTask((string)task.Xml, sid, launcher))
                    throw new InvalidOperationException("The task folder contains a different registration.");
                owned.Add(sid + (((bool)task.Enabled) ? "|1" : "|0"));
            }
            return owned.ToArray();
        }

        internal static void RemoveFolder(string launcher)
        {
            var state = Capture(launcher);
            if (state.Length == 0) return;
            dynamic scheduler = Connect();
            dynamic root = scheduler.GetFolder("\\");
            dynamic folder = scheduler.GetFolder("\\" + FolderName);
            for (int i = 1; i < state.Length; i++) folder.DeleteTask(state[i].Split('|')[0], 0);
            root.DeleteFolder(FolderName, 0);
        }

        internal static void Restore(string launcher, string[] state)
        {
            if (state.Length == 0) { RemoveFolder(launcher); return; }
            if (state.Length > 4097 || state[0] != "folder") throw new InvalidDataException();
            InstallFolder();
            dynamic scheduler = Connect();
            dynamic folder = scheduler.GetFolder("\\" + FolderName);
            for (int i = 1; i < state.Length; i++)
            {
                string[] parts = state[i].Split('|');
                if (parts.Length != 2 || (parts[1] != "1" && parts[1] != "0") ||
                    new SecurityIdentifier(parts[0]).Value != parts[0]) throw new InvalidDataException();
                string sid = parts[0];
                dynamic task = null;
                try { task = folder.GetTask(sid); }
                catch (Exception e) when (Missing(e)) { }
                if (task == null)
                {
                    string security = "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;" + sid + ")";
                    task = folder.RegisterTask(sid, Definition(sid, launcher), 2, sid, null, 3, security);
                }
                else if (!OwnsTask((string)task.Xml, sid, launcher)) throw new InvalidOperationException();
                task.Enabled = parts[1] == "1";
            }
        }
    }
}
