using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

internal enum SetupOperation { Install, Remove, Repair }
internal enum Phase
{
    Prepare, InstallFiles, RemoveFiles, CreateShortcuts, RemoveShortcuts, WriteRegistryValues,
    RemoveRegistryValues, RegisterProduct, UnpublishFeatures, PublishProduct, Rollback, Finalize,
    RestoreRunning, ServiceAbsent, OtherOwner, RestoreFailed, RollbackIncomplete, BeforeExecution,
    ClosingProcesses, ClosedProcesses, StartupFolder, RemovedIntegrations, Completed, Canceled, Failed,
    ProgressUnavailable
}

internal sealed class Snapshot
{
    internal SetupOperation Operation;
    internal bool Chinese;
    internal bool Admitted;
    internal bool Closed;
    internal int Progress;
    internal int Count;
    internal int ViewError;
    internal readonly int[] History = new int[32];
    internal Phase? Receipt;

    internal void Add(Phase phase)
    {
        if (Count != 0 && History[Count - 1] == (int)phase) return;
        if (Count == History.Length)
        {
            Array.Copy(History, 1, History, 0, Count - 1);
            Count--;
        }
        History[Count++] = (int)phase;
    }

    internal static string TextKey(Phase phase)
    {
        switch (phase)
        {
            case Phase.RestoreRunning: return "restoreDone";
            case Phase.ServiceAbsent: return "restoreSkipped";
            case Phase.OtherOwner: return "otherNotice";
            case Phase.RollbackIncomplete: return "partialRollback";
            default: return phase.ToString();
        }
    }
}

// An anonymous installation-specific name is held only by the original full-UI session.
// This fixed-size display state never authorizes an action or supplies a privileged input.
internal sealed class WizardState : IDisposable
{
    private const int Capacity = 256;
    private const int CancelOffset = 240;
    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor view;
    private readonly Mutex gate;
    internal readonly EventWaitHandle Changed;
    internal readonly EventWaitHandle Ready;
    internal readonly string Id;

    internal WizardState(string id, bool create)
    {
        Guid parsed;
        if (!Guid.TryParseExact(id, "N", out parsed)) throw new ArgumentException("Invalid wizard session.");
        Id = id;
        string prefix = @"Local\opssh.wizard." + id;
        try
        {
            map = create ? MemoryMappedFile.CreateNew(prefix, Capacity) : MemoryMappedFile.OpenExisting(prefix);
            view = map.CreateViewAccessor(0, Capacity);
            gate = create ? new Mutex(false, prefix + ".lock") : Mutex.OpenExisting(prefix + ".lock");
            Changed = create ? new EventWaitHandle(false, EventResetMode.AutoReset, prefix + ".changed") :
                               EventWaitHandle.OpenExisting(prefix + ".changed");
            Ready = create ? new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".ready") :
                             EventWaitHandle.OpenExisting(prefix + ".ready");
        }
        catch { Dispose(); throw; }
    }

    private void Lock()
    {
        try { if (!gate.WaitOne(1500)) throw new TimeoutException("Installer display state unavailable."); }
        catch (AbandonedMutexException) { }
    }

    internal bool Canceled { get { return view.ReadInt32(CancelOffset) == 1; } }
    internal void Cancel() { view.Write(CancelOffset, 1); }

    internal void Publish(Snapshot value)
    {
        Lock();
        try
        {
            view.Write(0, (int)value.Operation);
            view.Write(4, value.Chinese ? 1 : 0);
            view.Write(8, value.Admitted ? 1 : 0);
            view.Write(12, value.Closed ? 1 : 0);
            view.Write(16, value.Progress);
            view.Write(20, value.Count);
            view.Write(24, value.Receipt.HasValue ? (int)value.Receipt.Value : -1);
            view.Write(28, value.ViewError);
            view.WriteArray(32, value.History, 0, value.Count);
        }
        finally { gate.ReleaseMutex(); }
        Changed.Set();
    }

    internal Snapshot Read()
    {
        Lock();
        try
        {
            var result = new Snapshot();
            result.Operation = (SetupOperation)Math.Max(0, Math.Min(2, view.ReadInt32(0)));
            result.Chinese = view.ReadInt32(4) == 1;
            result.Admitted = view.ReadInt32(8) == 1;
            result.Closed = view.ReadInt32(12) == 1;
            result.Progress = Math.Max(0, Math.Min(1000, view.ReadInt32(16)));
            result.Count = Math.Max(0, Math.Min(result.History.Length, view.ReadInt32(20)));
            int receipt = view.ReadInt32(24);
            result.ViewError = view.ReadInt32(28);
            if (receipt >= (int)Phase.RestoreRunning && receipt <= (int)Phase.RollbackIncomplete) result.Receipt = (Phase)receipt;
            view.ReadArray(32, result.History, 0, result.Count);
            for (int i = 0; i < result.Count; i++)
                if (result.History[i] < 0 || result.History[i] > (int)Phase.ProgressUnavailable) result.History[i] = (int)Phase.Prepare;
            return result;
        }
        finally { gate.ReleaseMutex(); }
    }

    public void Dispose()
    {
        if (Ready != null) Ready.Dispose();
        if (Changed != null) Changed.Dispose();
        if (gate != null) gate.Dispose();
        if (view != null) view.Dispose();
        if (map != null) map.Dispose();
    }
}
