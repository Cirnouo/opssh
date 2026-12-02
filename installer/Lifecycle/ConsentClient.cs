using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.Threading;

internal sealed class ConsentClient : IDisposable
{
    private readonly string product, sid, cachedPath, sessionId;
    private readonly EventWaitHandle request;
    private readonly ManualResetEvent stop = new ManualResetEvent(false);
    private readonly Thread worker;
    private Process broker;
    private MaintenanceRequest bound;
    private bool cached;
    private int closing, abandon;

    internal ConsentClient(string productCode, string resources, string session)
    {
        product = productCode;
        cachedPath = Path.Combine(resources, MaintenanceImage.Name);
        sessionId = session;
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
        try
        {
            request = ConsentHandoff.Listen(sessionId);
            worker = new Thread(Serve) { IsBackground = true };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        catch { if (request != null) request.Dispose(); stop.Dispose(); throw; }
    }

    private void Serve()
    {
        try
        {
            var handles = new WaitHandle[] { stop, request };
            while (WaitHandle.WaitAny(handles) == 1)
                try { Authorize(); } catch (Exception) { }
        }
        finally
        {
            try { if (Interlocked.CompareExchange(ref abandon, 0, 0) != 0) AbandonBeforeExecution(); }
            catch (Exception) { }
            try { ReleaseBroker(); } finally { request.Dispose(); stop.Dispose(); }
        }
    }

    private void Authorize()
    {
        using (var requestState = new ConsentHandoff(sessionId, false))
        {
            string path;
            var binding = requestState.Read(out path);
            try
            {
                if (!String.Equals(product, binding.Product, StringComparison.OrdinalIgnoreCase) ||
                    binding.Scope != "user" || binding.Sid != sid || (broker != null && !broker.HasExited))
                    return;
                using (WindowsIdentity.Impersonate(IntPtr.Zero))
                {
                    if (!cached)
                    {
                        using (var source = MaintenanceImage.Open(path)) source.CopyTo(cachedPath);
                        cached = true;
                    }
                    using (var image = MaintenanceImage.Open(cachedPath))
                    {
                        if (broker != null) { broker.Dispose(); broker = null; }
                        int clientPid;
                        using (var client = Process.GetCurrentProcess()) clientPid = client.Id;
                        broker = image.Start("arm " + binding.Arguments + " " + clientPid.ToString(CultureInfo.InvariantCulture), true);
                        binding.Broker = broker.Id;
                        bound = binding;
                        if (binding.Run(image, "ready") == 0 && !broker.HasExited) requestState.SetResult(1, broker.Id);
                    }
                }
            }
            catch (Win32Exception error)
            {
                requestState.SetResult(error.NativeErrorCode == 1223 ? 2 : 3, 0);
            }
            catch (Exception) { requestState.SetResult(3, 0); }
            finally
            {
                bool received = requestState.Answer(binding.Nonce);
                if (bound == binding && (!received || requestState.Decision != 1)) AbandonBeforeExecution();
            }
        }
    }

    private void AbandonBeforeExecution()
    {
        if (broker == null || broker.HasExited || bound == null || !cached) return;
        using (WindowsIdentity.Impersonate(IntPtr.Zero))
        using (var image = MaintenanceImage.Open(cachedPath))
            image.Run("signal rollback " + bound.Nonce + " " + broker.Id.ToString(CultureInfo.InvariantCulture), 10000);
    }

    private void ReleaseBroker()
    {
        bool canRemove = broker == null || broker.WaitForExit(1200);
        if (broker != null) { broker.Dispose(); broker = null; }
        if (cached && canRemove)
        {
            try { File.Delete(cachedPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal void Close(bool beforeExecution)
    {
        if (Interlocked.Exchange(ref closing, 1) != 0) return;
        if (beforeExecution) Interlocked.Exchange(ref abandon, 1);
        stop.Set();
        // An outstanding system consent prompt can outlive the modal client. The
        // worker retains its handles until the answer or process termination.
        worker.Join(3500);
    }

    public void Dispose() { Close(true); }
}
