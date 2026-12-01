using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace Opssh.Tray;

internal enum AgentServiceAction { Enable, Restore, AbortEnable }

internal interface IServiceTransaction
{
    Task<string> RunAsync(string nonce, AgentServiceAction action, Func<string, CancellationToken, Task<bool>> handle,
        CancellationToken cancellation);
}

// The tray retains its token and owns the core pipe and user settings throughout consent.
// Only the bundled helper receives the explicit Windows administrator grant.
internal sealed class ServiceTransaction : IServiceTransaction
{
    internal static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public async Task<string> RunAsync(string nonce, AgentServiceAction action, Func<string, CancellationToken, Task<bool>> handle,
        CancellationToken cancellation)
    {
        if (!Guid.TryParseExact(nonce, "N", out var id) || id.ToString("N") != nonce)
            throw new InvalidDataException("Invalid service transaction identifier.");

        cancellation.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        using var server = CoreProcess.CreatePrivateServer(@"\\.\pipe\opssh-service-" + nonce, allowServiceHelper: true);
        var elevated = IsElevated();
        var launch = Task.Run(() =>
        {
            using var helperImage = BundledServiceHelper.Open();
            token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(helperImage.ImagePath)
            {
                UseShellExecute = true, Verb = elevated ? "open" : "runas",
                WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory
            };
            start.ArgumentList.Add(nonce);
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            return Process.Start(start) ?? throw new IOException("Could not start the service helper.");
        }, token);
        Process helper;
        try { helper = await launch.WaitAsync(token); }
        catch
        {
            // ShellExecute can outlive a dismissed window. A late helper gets no go-ahead.
            _ = DisposeLateAsync(launch);
            throw;
        }

        using (helper)
        {
            var exited = helper.WaitForExitAsync(token);
            var connected = server.WaitForConnectionAsync(token);
            if (await Task.WhenAny(connected, exited) == exited && !connected.IsCompleted)
            {
                await exited;
                throw new IOException("The service helper exited before connecting.");
            }
            await connected;
            if (helper.HasExited || !CoreProcess.IsConnectedClient(server, helper.Id))
                throw new IOException("The service helper identity did not match.");

            using var reader = new StreamReader(server, new UTF8Encoding(false, true), false, 128, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), 128, leaveOpen: true) { NewLine = "\n" };
            return await ExchangeAsync(reader, writer, action, handle, cancellation);
        }
    }

    internal static async Task<string> ExchangeAsync(TextReader reader, TextWriter writer, AgentServiceAction action,
        Func<string, CancellationToken, Task<bool>> handle, CancellationToken cancellation)
    {
        using var channel = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var greeting = CancellationTokenSource.CreateLinkedTokenSource(cancellation, channel.Token);
        using var writeLock = new SemaphoreSlim(1, 1);
        var unit = new char[1];
        var buffer = new char[64];
        async Task<string> ReadAsync(CancellationToken token)
        {
            for (var i = 0; i < buffer.Length; i++)
            {
                if (await reader.ReadAsync(unit.AsMemory(), token) == 0)
                    throw new EndOfStreamException();
                if (unit[0] == '\n')
                {
                    var length = i > 0 && buffer[i - 1] == '\r' ? i - 1 : i;
                    if (length == 0)
                        break;
                    return new string(buffer, 0, length);
                }
                if (unit[0] is not (>= 'a' and <= 'z' or '-' or '\r'))
                    break;
                buffer[i] = unit[0];
            }
            throw new InvalidDataException("Invalid service helper reply.");
        }
        async Task SendAsync(string value)
        {
            await writeLock.WaitAsync(channel.Token);
            try
            {
                await writer.WriteLineAsync(value.AsMemory(), channel.Token);
                await writer.FlushAsync(channel.Token);
            }
            finally { writeLock.Release(); }
        }

        if (await ReadAsync(greeting.Token) != "ready")
            throw new InvalidDataException("Unexpected service helper greeting.");
        cancellation.ThrowIfCancellationRequested();
        if (!await handle("ready", greeting.Token))
            return "write-failed";
        if (cancellation.IsCancellationRequested)
            return "canceled";
        await SendAsync(action switch
        {
            AgentServiceAction.Enable => "enable",
            AgentServiceAction.Restore => "restore",
            AgentServiceAction.AbortEnable => "abort-enable",
            _ => throw new InvalidDataException("Unknown service operation.")
        });
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Register(() => canceled.TrySetResult());
        var monitor = CancelOnceAsync();
        try
        {
            for (var i = 0; i < 80; i++)
            {
                var step = await ReadAsync(channel.Token);
                switch (step)
                {
                    case "stop": case "disable": case "automatic": case "start": case "absent": case "rollback":
                        await handle(step, channel.Token);
                        break;
                    case "pipe-on": case "pipe-off": case "save":
                        var accepted = false;
                        try { accepted = !cancellation.IsCancellationRequested && await handle(step, greeting.Token); }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                        await SendAsync(accepted ? "ok" : "fail");
                        break;
                    case "undo-pipe-on": case "undo-pipe-off": case "undo-save": case "confirm":
                        await SendAsync(await handle(step, channel.Token) ? "ok" : "fail");
                        break;
                    case "done":
                        var saved = await handle(step, channel.Token);
                        await SendAsync(saved ? "ok" : "fail");
                        return saved ? "done" : "pending";
                    case "restored" when action == AgentServiceAction.AbortEnable:
                    case "pending": case "failed": case "canceled": case "busy": case "occupied": case "stopped-auto":
                        return step;
                    default:
                        throw new InvalidDataException("Unexpected service helper operation.");
                }
            }
            throw new InvalidDataException("Too many service helper messages.");
        }
        finally
        {
            finished.TrySetResult();
            await monitor;
        }

        async Task CancelOnceAsync()
        {
            await Task.WhenAny(canceled.Task, finished.Task);
            if (!cancellation.IsCancellationRequested)
                return;
            // Keep the original session alive for compensation after its window closes.
            channel.CancelAfter(TimeSpan.FromSeconds(50));
            try { await SendAsync("cancel"); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                channel.Cancel();
            }
        }
    }

    private static async Task DisposeLateAsync(Task<Process> launch)
    {
        try { (await launch.ConfigureAwait(false)).Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidDataException or
            InvalidOperationException or UnauthorizedAccessException or OperationCanceledException) { }
    }
}
