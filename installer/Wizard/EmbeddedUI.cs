using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Opssh.Installation;
using WixToolset.Dtf.WindowsInstaller;

public sealed class OpsshEmbeddedUI : IEmbeddedUI
{
    private WizardState state;
    private readonly Snapshot display = new Snapshot();
    private Process view;
    private string viewPath;
    private ConsentClient consent;
    private InstalledProduct previous;
    private bool previouslyRunning, rollingBack;
    private long total, position;
    private int actionStep;
    private bool backwards;
    private bool executionProgress;
    private bool cancellationReturned;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int information, out int value, int length, out int size);

    public bool Initialize(Session session, string resources, ref InstallUIOptions level)
    {
        if ((((int)level) & 15) != (int)InstallUIOptions.Full) return false;
        try
        {
            using (WindowsIdentity.Impersonate(IntPtr.Zero))
                state = new WizardState(Guid.NewGuid().ToString("N"), true);
            consent = new ConsentClient(session["ProductCode"], resources, state.Id);
            try { previous = InstalledProduct.ForInteractiveRollback(session); }
            catch (Exception) { previous = null; }
            state.Publish(display);
            viewPath = Path.Combine(resources, "ProgressView.exe");
            session["OpsshWizardSession"] = state.Id;
            session["OpsshWindowsLanguage"] = WizardText.WindowsUsesChinese() ? "zh-CN" : "en-US";
            using (var identity = WindowsIdentity.GetCurrent())
            {
                int elevated, size;
                if (GetTokenInformation(identity.Token, 20, out elevated, sizeof(int), out size) && elevated != 0)
                    session["OpsshUiElevated"] = "1";
            }
            return true; // Keep the original FULL internal UI level and its native modal dialogs.
        }
        catch
        {
            Shutdown();
            return false;
        }
    }

    private void Progress(Record record)
    {
        if (record == null || record.FieldCount < 2) return;
        int amount = Math.Max(0, record.GetInteger(2));
        int kind = record.GetInteger(1);
        if (kind == 0) executionProgress = record.FieldCount < 4 || record.GetInteger(4) == 0;
        if (!executionProgress) return;
        switch (kind)
        {
            case 0:
                total = amount;
                backwards = record.FieldCount >= 3 && record.GetInteger(3) != 0;
                position = backwards ? total : 0;
                actionStep = 0;
                if (backwards && display.Admitted && !display.Closed) Add(Phase.Rollback);
                break;
            case 1:
                actionStep = record.FieldCount >= 3 && record.GetInteger(3) == 1 ? amount : 0;
                return;
            case 2:
                Advance(amount);
                break;
            case 3:
                total = Math.Min(Int32.MaxValue, total + amount);
                break;
            default: return;
        }
        UpdateFraction();
    }

    private void Advance(int amount)
    {
        position = Math.Max(0L, Math.Min(total, position + (backwards ? -(long)amount : amount)));
    }

    private void UpdateFraction()
    {
        int fraction = total > 0 ? (int)(position * 1000 / total) : 0;
        if (display.Progress != fraction)
        {
            display.Progress = fraction;
            if (display.Admitted && !display.Closed) state.Publish(display);
        }
    }

    private void Add(Phase phase)
    {
        display.Add(phase);
        state.Publish(display);
    }

    private void OpenProgress()
    {
        // Windows Installer has now entered its deferred script, after any consent.
        // The view and its display-only IPC belong to the original interactive client.
        int error = 0;
        try
        {
            using (WindowsIdentity.Impersonate(IntPtr.Zero))
            using (var owner = Process.GetCurrentProcess())
            {
                var start = new ProcessStartInfo(viewPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    Arguments = state.Id + " " + owner.Id.ToString(CultureInfo.InvariantCulture)
                };
                view = Process.Start(start);
                using (var exited = new EventWaitHandle(false, EventResetMode.ManualReset))
                {
                    exited.SafeWaitHandle = new SafeWaitHandle(view.Handle, false);
                    int signal = WaitHandle.WaitAny(new WaitHandle[] { state.Ready, exited }, 15000);
                    if (signal == 1) error = Math.Max(1, view.ExitCode);
                    else if (signal != 0) error = 1460;
                }
            }
        }
        catch (Exception) { error = 11; }
        if (error != 0)
        {
            display.ViewError = error;
            Add(Phase.ProgressUnavailable);
        }
    }

    private static bool TryReceipt(string value, out Phase phase)
    {
        switch (value)
        {
            case "restore-running": phase = Phase.RestoreRunning; return true;
            case "service-absent": phase = Phase.ServiceAbsent; return true;
            case "other-owner": phase = Phase.OtherOwner; return true;
            case "restore-failed": phase = Phase.RestoreFailed; return true;
            case "rollback-incomplete": phase = Phase.RollbackIncomplete; return true;
            default: phase = Phase.Prepare; return false;
        }
    }

    private void Mark(string value)
    {
        switch (value)
        {
            case "begin":
                display.Admitted = true;
                Add(Phase.Prepare);
                OpenProgress();
                return;
            case "end":
                display.Closed = true;
                Add(Phase.Finalize);
                return;
            case "rollback":
                rollingBack = true;
                display.Closed = true;
                Add(Phase.Rollback);
                return;
            case "install-en": case "install-zh": display.Operation = SetupOperation.Install; break;
            case "remove-en": case "remove-zh": display.Operation = SetupOperation.Remove; break;
            case "repair-en": case "repair-zh": display.Operation = SetupOperation.Repair; break;
            default: return;
        }
        display.Chinese = value.EndsWith("-zh", StringComparison.Ordinal);
        state.Publish(display);
    }

    public MessageResult ProcessMessage(InstallMessage type, Record record, MessageButtons buttons, MessageIcon icon, MessageDefaultButton defaultButton)
    {
        if (state == null || record == null) return MessageResult.None;
        if (type == InstallMessage.FilesInUse || type == InstallMessage.RMFilesInUse)
        {
            // Costing runs before our authorized shutdown. Only defer verified
            // supervised owners. Apply checks all exact files again after shutdown.
            try
            {
                using (WindowsIdentity.Impersonate(IntPtr.Zero))
                    if (!display.Admitted && previous != null && InstalledProcesses.CanReplaceFiles(previous.Root,
                        InstalledProduct.PayloadFiles(previous.Root, previous.CachedPackage), true)) return MessageResult.Ignore;
            }
            catch (Exception) { }
            return type == InstallMessage.RMFilesInUse ? MessageResult.No : MessageResult.None;
        }
        if (type == InstallMessage.ShowDialog)
        {
            string name = record.GetString(record.FieldCount == 0 ? 0 : 1);
            if (name == "UserExit" || name == "FatalError" || name == "ExitDialog")
            {
                display.Closed = true;
                if (!display.Admitted && name != "ExitDialog") Add(Phase.BeforeExecution);
                if (name != "ExitDialog" && previous != null && previouslyRunning)
                {
                    try
                    {
                        using (WindowsIdentity.Impersonate(IntPtr.Zero))
                        {
                            bool restored = rollingBack && previous.StillRegistered()
                                ? InstalledProcesses.RestartInOriginalClient(previous.Root, previous.UserSid)
                                : InstalledProcesses.WasRunning(previous.Root, previous.UserSid);
                            if (!restored) Add(Phase.RollbackIncomplete);
                        }
                    }
                    catch (Exception) { Add(Phase.RollbackIncomplete); }
                }
                Add(name == "UserExit" ? Phase.Canceled : name == "FatalError" ? Phase.Failed : Phase.Completed);
                CloseView();
            }
        }
        else if (type == InstallMessage.Progress) Progress(record);
        else if (type == InstallMessage.ActionData)
        {
            string source = record.FieldCount >= 2 ? record.GetString(1) : null;
            if (source == "opssh.wizard.v1")
            {
                string signal = record.GetString(2);
                Mark(signal);
                if (signal == "begin" && display.ViewError != 0) return MessageResult.Abort;
            }
            else if (source == "opssh.lifecycle.v1")
            {
                Phase phase;
                string activity = record.GetString(2);
                if (activity == "before-stop")
                {
                    Add(Phase.ClosingProcesses);
                    try
                    {
                        using (WindowsIdentity.Impersonate(IntPtr.Zero))
                            previouslyRunning = previous != null && InstalledProcesses.WasRunning(previous.Root, previous.UserSid);
                    }
                    catch (Exception) { previouslyRunning = false; }
                }
                else if (activity == "stopped") Add(Phase.ClosedProcesses);
                else if (activity == "startup-folder") Add(Phase.StartupFolder);
                else if (activity == "removed-integrations") Add(Phase.RemovedIntegrations);
                else if (TryReceipt(activity, out phase))
                {
                    display.Receipt = phase;
                    Add(phase);
                }
            }
            else if (display.Admitted && actionStep != 0) { Advance(actionStep); UpdateFraction(); }
        }
        else if (type == InstallMessage.ActionStart && display.Admitted && !display.Closed && record.FieldCount >= 1)
        {
            actionStep = 0;
            // MSI action names are fixed identifiers. Do not display raw ActionData, paths or errors.
            Phase phase;
            string name = record.GetString(1);
            if (name != null && name.Length <= 32 && Enum.TryParse(name, false, out phase) &&
                phase >= Phase.InstallFiles && phase <= Phase.PublishProduct && phase.ToString() == name)
                Add(phase);
        }
        if (display.Admitted && !display.Closed && !cancellationReturned && (type == InstallMessage.Progress || type == InstallMessage.ActionData))
        {
            if (state.Canceled || (view != null && view.HasExited))
            {
                cancellationReturned = true;
                return MessageResult.Cancel;
            }
        }
        return MessageResult.None;
    }

    private void CloseView()
    {
        if (view == null) return;
        try
        {
            if (!view.WaitForExit(3000) && !view.HasExited) view.Kill();
        }
        catch (InvalidOperationException) { }
        finally { view.Dispose(); view = null; }
    }

    public void Shutdown()
    {
        if (state == null) return;
        try { display.Closed = true; state.Publish(display); CloseView(); }
        finally
        {
            if (consent != null)
            {
                consent.Close(!display.Admitted);
                consent = null;
            }
            state.Dispose();
            state = null;
        }
    }
}
