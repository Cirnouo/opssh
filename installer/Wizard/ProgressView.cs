using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

// The executable is an opaque resource of the product MSI. All windows are Dialog-table controls
// rendered by msi.dll. The view database contains no payload and cannot execute an installation.
internal static class ProgressView
{
    [DllImport("msi.dll")] private static extern int MsiSetInternalUI(int level, IntPtr owner);
    [DllImport("msi.dll", CharSet=CharSet.Unicode)] private static extern uint MsiOpenPackageEx(string path, uint options, out uint package);
    [DllImport("msi.dll", CharSet=CharSet.Unicode)] private static extern uint MsiDoAction(uint package, string name);
    [DllImport("msi.dll", CharSet=CharSet.Unicode)] private static extern uint MsiSetProperty(uint package, string name, string value);
    [DllImport("msi.dll", CharSet=CharSet.Unicode)] private static extern uint MsiGetProperty(uint package, string name, StringBuilder value, ref uint chars);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(uint handle);
    [DllImport("msi.dll")] private static extern uint MsiCreateRecord(uint fields);
    [DllImport("msi.dll")] private static extern uint MsiRecordSetInteger(uint record, uint field, int value);
    [DllImport("msi.dll", CharSet=CharSet.Unicode)] private static extern uint MsiRecordSetString(uint record, uint field, string value);
    [DllImport("msi.dll")] private static extern int MsiProcessMessage(uint package, int type, uint record);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr[] handles, uint timeout, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int processId);

    private static bool SendProgress(uint view, bool reset, int amount)
    {
        uint record = MsiCreateRecord(4);
        try
        {
            MsiRecordSetInteger(record, 1, reset ? 0 : 2);
            MsiRecordSetInteger(record, 2, amount);
            MsiRecordSetInteger(record, 3, 0);
            MsiRecordSetInteger(record, 4, 0);
            return MsiProcessMessage(view, 0x0a000000, record) != 2;
        }
        finally { MsiCloseHandle(record); }
    }

    private static bool RenderActivity(uint view, WizardText strings, Snapshot state)
    {
        uint record = MsiCreateRecord(3);
        try
        {
            var history = new StringBuilder();
            string current = strings["Prepare"];
            for (int i = Math.Max(0, state.Count - 5); i < state.Count; i++)
            {
                current = strings[Snapshot.TextKey((Phase)state.History[i])];
                if (history.Length != 0) history.AppendLine();
                history.Append(current);
            }
            MsiRecordSetString(record, 1, "OpsshOperation");
            MsiRecordSetString(record, 2, current);
            MsiRecordSetString(record, 3, "[1]");
            if (MsiProcessMessage(view, 0x08000000, record) == 2) return false;
            MsiRecordSetString(record, 1, history.ToString());
            return MsiProcessMessage(view, 0x09000000, record) != 2;
        }
        finally { MsiCloseHandle(record); }
    }

    private static bool Canceled(uint view)
    {
        var value = new StringBuilder(4);
        uint length = 4;
        return MsiGetProperty(view, "OpsshCancelRequested", value, ref length) == 0 && value.ToString() == "1";
    }

    private static bool OpenDialog(uint view, WizardText strings, Snapshot state)
    {
        MsiSetProperty(view, "OpsshViewOnly", "1");
        foreach (string key in new[] { "Window", "ProgressDlgStatusLabel", "ActionLog", "WixUIBack", "WixUINext", "WixUICancel", "WixUIYes", "WixUINo", "CancelPrompt" })
            MsiSetProperty(view, "T" + key, strings[key]);
        bool removing = state.Operation == SetupOperation.Remove;
        MsiSetProperty(view, "OpsshProgressTitle", strings[state.Operation == SetupOperation.Repair ? "Repairing" :
            removing ? "ProgressDlgTitleRemoving" : "ProgressDlgTitleInstalling"]);
        MsiSetProperty(view, "OpsshProgressIntro", strings[removing ? "ProgressDlgTextRemoving" : "ProgressDlgTextInstalling"]);
        return MsiDoAction(view, "ProgressDlg") == 0 && SendProgress(view, true, 1000);
    }

    private static int Run(WizardState shared, SafeWaitHandle parent)
    {
        Snapshot initial = shared.Read();
        if (initial.Closed || !initial.Admitted) return 3;
        MsiSetInternalUI(5, IntPtr.Zero);
        uint view;
        uint status = MsiOpenPackageEx(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ViewData.msi"), 1, out view);
        if (status != 0) return (int)status;
        try
        {
            IntPtr[] handles = { parent.DangerousGetHandle(), shared.Changed.SafeWaitHandle.DangerousGetHandle() };
            WizardText strings = null;
            int progress = 0, lastCount = -1, lastPhase = -1;
            bool cancelSent = false;
            while (true)
            {
                Snapshot state = shared.Read();
                if (state.Closed) return 0;
                if (state.Admitted)
                {
                    if (strings == null)
                    {
                        strings = new WizardText(state.Chinese);
                        if (!OpenDialog(view, strings, state)) return 4;
                        Application.DoEvents();
                        shared.Ready.Set();
                    }
                    bool keepGoing = true;
                    if (state.Progress < progress) { keepGoing = SendProgress(view, true, 1000); progress = 0; }
                    if (state.Progress > progress) keepGoing &= SendProgress(view, false, state.Progress - progress);
                    progress = state.Progress;
                    int phase = state.Count == 0 ? -1 : state.History[state.Count - 1];
                    if (lastCount != state.Count || lastPhase != phase)
                    {
                        keepGoing &= RenderActivity(view, strings, state);
                        lastCount = state.Count;
                        lastPhase = phase;
                    }
                    if (!cancelSent && (!keepGoing || Canceled(view)))
                    {
                        shared.Cancel();
                        cancelSent = true;
                    }
                }
                uint reason = MsgWaitForMultipleObjectsEx(2, handles, UInt32.MaxValue, 0x04ff, 4);
                if (reason == 0) return 0;
                if (reason == 2) Application.DoEvents();
                else if (reason != 1) return 5;
            }
        }
        finally { MsiCloseHandle(view); }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        int parentId;
        if (args.Length != 2 || !Int32.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out parentId)) return 1;
        try
        {
            using (var parent = OpenProcess(0x00100000, false, parentId)) // SYNCHRONIZE
            using (var shared = new WizardState(args[0], false))
                return parent.IsInvalid ? 6 : Run(shared, parent);
        }
        catch (UnauthorizedAccessException) { return 7; }
        catch (WaitHandleCannotBeOpenedException) { return 8; }
        catch (IOException) { return 9; }
        catch (Exception) { return 10; }
    }
}
