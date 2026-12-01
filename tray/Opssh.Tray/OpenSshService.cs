using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Opssh.Tray;

internal sealed record OpenSshState(bool Exists, int Start, bool Delayed, bool Running)
{
    internal bool Automatic => Start == 2;
}

internal enum AgentClaim { None, Owned, Pending, Released, Other }
internal sealed record AgentEnvironment(OpenSshState Service, string Pipe, AgentClaim Claim, bool Match, bool Confirmed, bool Drift);

internal interface IOpenSshService
{
    bool Exists();
    Task<AgentEnvironment> InspectAsync(string? nonce, CancellationToken cancellation);
}

internal sealed class OpenSshService : IOpenSshService
{
    internal const string Pipe = @"\\.\pipe\openssh-ssh-agent";

    // The shield uses a cheap read-only existence check. The actual change uses the
    // helper's complete service, protected-record and kernel pipe inspection.
    public bool Exists()
    {
        using var manager = OpenSCManagerW(null, null, 1);
        if (manager.IsInvalid)
            throw NativeError();
        using var service = OpenServiceW(manager, "ssh-agent", 4);
        if (!service.IsInvalid)
            return true;
        if (Marshal.GetLastWin32Error() == 1060)
            return false;
        throw NativeError();
    }

    public async Task<AgentEnvironment> InspectAsync(string? nonce, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var process = await Task.Run(() =>
        {
            using var helper = BundledServiceHelper.Open();
            var start = new ProcessStartInfo(helper.ImagePath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                WorkingDirectory = Environment.SystemDirectory
            };
            start.ArgumentList.Add("inspect");
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            if (nonce is not null)
                start.ArgumentList.Add(nonce);
            token.ThrowIfCancellationRequested();
            return Process.Start(start) ?? throw new IOException("Could not inspect the default agent.");
        }, token);
        try
        {
            var output = new byte[1025];
            var used = 0;
            while (used < output.Length)
            {
                var read = await process.StandardOutput.BaseStream.ReadAsync(output.AsMemory(used), token);
                if (read == 0)
                    break;
                used += read;
            }
            if (used is 0 or > 1024)
                throw new InvalidDataException("Invalid service inspection.");
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
                throw new IOException("Could not verify the default agent.");
            return Decode(output.AsMemory(0, used));
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
        }
    }

    internal static AgentEnvironment Decode(ReadOnlyMemory<byte> input)
    {
        try
        {
            using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 3 });
            var root = json.RootElement;
            var service = root.GetProperty("service");
            var state = new OpenSshState(service.GetProperty("exists").GetBoolean(), service.GetProperty("start").GetInt32(),
                service.GetProperty("delayed").GetBoolean(), service.GetProperty("running").GetBoolean());
            var pipe = root.GetProperty("pipe").GetString();
            if (root.GetProperty("version").GetInt32() != 1 || pipe is not ("none" or "inbox" or "self" or "other") ||
                (state.Exists ? state.Start is < 2 or > 4 : state.Start != 0 || state.Delayed || state.Running))
                throw new InvalidDataException("Invalid service snapshot.");
            var claim = root.GetProperty("claim").GetString() switch
            {
                "none" => AgentClaim.None, "pending" => AgentClaim.Pending, "claimed" => AgentClaim.Owned,
                "released" => AgentClaim.Released, "other" => AgentClaim.Other,
                _ => throw new InvalidDataException("Invalid service receipt.")
            };
            return new(state, pipe, claim, root.GetProperty("match").GetBoolean(),
                root.GetProperty("confirmed").GetBoolean(), root.GetProperty("drift").GetBoolean());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid service inspection.");
        }
    }

    private static Win32Exception NativeError() => new(Marshal.GetLastWin32Error(), "Unable to inspect the Windows OpenSSH service.");

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern ServiceHandle OpenSCManagerW(string? computer, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint handle);
}
