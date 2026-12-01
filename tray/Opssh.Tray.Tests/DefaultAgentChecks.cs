using System.ComponentModel;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Opssh.Tray;

internal static class DefaultAgentChecks
{
    internal static void CheckRelease(string release)
    {
        using var assembly = File.OpenRead(Path.Combine(release, "opssh-tray.dll"));
        using var pe = new PEReader(assembly);
        var metadata = pe.GetMetadataReader();
        var hashes = new List<string?>();
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference)
                continue;
            var parent = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference)
                continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
            if (!metadata.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute") ||
                !metadata.StringComparer.Equals(type.Namespace, "System.Reflection"))
                continue;
            var value = metadata.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() == 1 && value.ReadSerializedString() == "OpsshServiceHelperSHA256")
                hashes.Add(value.ReadSerializedString());
        }
        using var verified = BundledServiceHelper.Open(Path.Combine(release, "opssh-agent-helper.exe"), hashes.Single());
    }

    internal static async Task RunAsync(CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("opssh-agent-checks-");
        var path = Path.Combine(directory.FullName, "system-agent.json");
        try
        {
            CheckHelperIdentity(directory.FullName);
            var service = new Inspector();
            var helper = new Helper();
            var agent = new DefaultAgent(service, path, helper);
            var stages = new List<DefaultAgentStage>();
            bool alias = false;
            Task<bool> SelectPipe(bool value, CancellationToken cancel)
            {
                cancel.ThrowIfCancellationRequested();
                alias = value;
                return Task.FromResult(true);
            }

            helper.Run = (_, _, _) => throw new Win32Exception(1223);
            Require(await agent.SetAsync(true, SelectPipe, token, stages.Add) == "Error.Canceled" &&
                !File.Exists(path) && !alias && helper.Invocations == 1, "canceling UAC leaves both owners untouched");

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            helper.Run = async (enable, message, ct) =>
            {
                Require(enable && await message("ready", ct), "the verified helper gets one explicit go-ahead");
                await message("stop", ct);
                started.SetResult();
                await proceed.Task.WaitAsync(ct);
                await message("disable", ct);
                Require(await message("pipe-on", ct) && await message("save", ct) && await message("confirm", ct) && await message("done", ct),
                    "pipe, disk and completion acknowledged");
                return "done";
            };
            stages.Clear();
            var enableTask = agent.SetAsync(true, SelectPipe, token, stages.Add);
            await started.Task.WaitAsync(token);
            Require(agent.Read() is { Enabled: false, Pending.To: true } &&
                stages.SequenceEqual([DefaultAgentStage.Checking, DefaultAgentStage.StoppingOpenSsh]),
                "only reached stages appear while the helper waits");
            proceed.SetResult();
            Require(await enableTask is null && alias && helper.Invocations == 2 &&
                agent.Read() is { Enabled: true, Machine: true, Pending: null } &&
                stages.SequenceEqual([DefaultAgentStage.Checking, DefaultAgentStage.StoppingOpenSsh,
                    DefaultAgentStage.DisablingOpenSsh, DefaultAgentStage.ReservingPipe, DefaultAgentStage.Saving]),
                "one helper covers stopping, disabling, claiming and saving");
            service.Claim = AgentClaim.Owned;
            service.State = new(true, 4, false, false);
            Require(await agent.CanResumeAsync(agent.Read()!, true, token) && !await agent.CanResumeAsync(agent.Read()!, false, token),
                "startup ownership and registration");
            service.Drift = true;
            Require(!await agent.CanResumeAsync(agent.Read()!, true, token), "a service changed since takeover is never reclaimed");
            service.Drift = false;
            service.Claim = AgentClaim.Other;
            Require(!await agent.CanResumeAsync(agent.Read()!, true, token) && await agent.SetAsync(false, SelectPipe, token) == "Error.PipeUnavailable",
                "a different installation cannot release another owner's service");
            service.Claim = AgentClaim.Owned;

            // Simulate losing the end of an elevated restore. Retrying must keep the
            // same journal and nonce through process restart and a canceled UAC.
            string oldNonce = "";
            helper.Run = async (enable, message, ct) =>
            {
                Require(!enable && await message("ready", ct), "restore ready");
                Require(await message("pipe-off", ct), "restore releases its own pipe first");
                oldNonce = agent.Read()!.Pending!.Nonce;
                throw new EndOfStreamException();
            };
            Require(await agent.SetAsync(false, SelectPipe, token) == "Startup.DefaultRecovery" &&
                agent.Read() is { Enabled: true, Pending.To: false } && !alias, "lost helper retains recovery intent");
            agent = new DefaultAgent(service, path, helper);
            helper.Run = (_, _, _) => throw new IOException("Fixture helper exited before connecting.");
            Require(await agent.SetAsync(false, SelectPipe, token) == "Startup.DefaultRecovery" &&
                agent.Read()?.Pending?.Nonce == oldNonce, "a helper that exits before connecting cannot retire the earlier receipt");
            helper.Run = (_, _, _) => throw new Win32Exception(1223);
            Require(await agent.SetAsync(false, SelectPipe, token) == "Startup.DefaultRecovery" &&
                agent.Read()?.Pending?.Nonce == oldNonce, "canceling a recovery prompt preserves the existing transaction");
            helper.Run = async (_, message, ct) =>
            {
                Require(helper.Nonce == oldNonce && await message("ready", ct), "restart rejoins the protected operation");
                Require(await message("pipe-off", ct), "the new core releases its alias");
                await message("automatic", ct);
                await message("start", ct);
                Require(await message("save", ct) && await message("confirm", ct) && await message("done", ct), "durable recovery acknowledgment");
                return "done";
            };
            Require(await agent.SetAsync(false, SelectPipe, token) is null &&
                agent.Read() is { Enabled: false, Pending: null } && !alias, "completed recovery clears the user intent");

            service.Claim = AgentClaim.None;
            helper.Run = async (_, message, ct) =>
            {
                Require(await message("ready", ct), "rollback ready");
                await message("stop", ct);
                await message("disable", ct);
                await message("rollback", ct);
                Require(await message("undo-pipe-off", ct) && await message("undo-save", ct), "same helper compensates");
                return "failed";
            };
            var count = helper.Invocations;
            Require(await agent.SetAsync(true, SelectPipe, token) == "Startup.DefaultChangeFailed" &&
                helper.Invocations == count + 1 && agent.Read() is { Enabled: false, Pending: null } && !alias,
                "an acknowledged rollback stays in one service transaction");

            helper.Run = (_, _, _) => throw new InvalidOperationException("unexpected elevation");
            service.State = new(false, 0, false, false);
            count = helper.Invocations;
            Require(await agent.SetAsync(true, SelectPipe, token) is null && alias &&
                agent.Read() is { Enabled: true, Machine: false, Pending: null }, "no-service enable");
            service.State = new(true, 2, false, false);
            Require(!await agent.CanResumeAsync(agent.Read()!, true, token), "a newly installed OpenSSH service prevents reclaim on startup");
            service.State = new(false, 0, false, false);
            Require(await agent.SetAsync(false, SelectPipe, token) is null && !alias && count == helper.Invocations,
                "no-service enable and restore do not elevate");
            Require(await agent.SetAsync(true, SelectPipe, token) is null, "select the local pipe before OpenSSH installation");
            service.State = new(true, 2, false, true);
            alias = false; // the first tray quit, then the newly installed inbox service took the pipe
            Require(!await agent.CanResumeAsync(agent.Read()!, true, token) &&
                await agent.SetAsync(false, SelectPipe, token) is null && !alias && helper.Invocations == count &&
                agent.Read() is { Enabled: false, Pending: null }, "clear a local-only preference when OpenSSH already serves the default");
            service.State = new(false, 0, false, false);
            Require(await agent.SetAsync(true, SelectPipe, token) is null, "select the local pipe before manual service installation");
            service.State = new(true, 3, false, false);
            alias = false;
            stages.Clear();
            Require(await agent.SetAsync(false, SelectPipe, token, stages.Add) is null && helper.Invocations == count &&
                stages.Contains(DefaultAgentStage.LocalSelectionCleared), "removing a stale choice preserves a separately installed, stopped service");
            service.State = new(true, 2, false, false);
            Require(await agent.SetAsync(true, SelectPipe, token) == "Startup.OpenSshStopped", "automatic stopped service");
            service.State = new(true, 3, false, true);
            Require(await agent.SetAsync(true, SelectPipe, token) == "Error.PipeUnavailable", "another pipe owner");

            var nonce = Guid.NewGuid().ToString("N");
            void Write(DefaultAgent.Journal journal) =>
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(journal, Protocol.Json));
            Write(new(2, false, Pending: new(nonce, false, true, false, true)));
            service.Claim = AgentClaim.Pending;
            service.Match = true;
            helper.Run = async (_, message, ct) =>
            {
                Require(helper.Action == AgentServiceAction.AbortEnable && helper.Nonce == nonce &&
                    await message("ready", ct) && await message("rollback", ct) &&
                    await message("undo-pipe-off", ct) && await message("undo-save", ct),
                    "without startup registration only the pending takeover is compensated");
                return "restored";
            };
            Require(await agent.SetAsync(false, SelectPipe, token) is null && !alias &&
                agent.Read() is { Enabled: false, Pending: null }, "a startup conflict leaves the restore operation available");
            count = helper.Invocations;
            service.Match = false;
            Write(new(2, false, Pending: new(nonce, false, true, false, true)));
            service.Claim = AgentClaim.Other;
            Require(await agent.SetAsync(false, SelectPipe, token) is null && helper.Invocations == count &&
                agent.Read() is { Enabled: false, Pending: null }, "settle an interrupted compensation after the next owner took the pipe");
            Write(new(2, true, Machine: true));
            service.Claim = AgentClaim.Owned;
            service.Drift = true;
            service.State = new(true, 3, false, false);
            Require(await agent.SetAsync(false, SelectPipe, token) == "Startup.DefaultRecovery" &&
                helper.Invocations == count, "release refuses an unexpected change to an existing service");
            service.State = new(false, 0, false, false);
            helper.Run = async (enable, message, ct) =>
            {
                Require(!enable && await message("ready", ct) && await message("pipe-off", ct), "release removed OpenSSH");
                await message("absent", ct);
                Require(await message("save", ct) && await message("confirm", ct) && await message("done", ct), "release receipt after removal");
                return "done";
            };
            Require(await agent.SetAsync(false, SelectPipe, token) is null && !alias &&
                agent.Read() is { Enabled: false, Machine: false, Pending: null } && helper.Invocations == count + 1,
                "the owner can release its claim after the optional OpenSSH feature was removed");
            count = helper.Invocations;
            service.Claim = AgentClaim.None;
            service.Drift = false;
            service.State = new(true, 3, false, true);
            Write(new(2, false, Pending: new(nonce, false, true, false, false)));
            Require(await agent.SetAsync(true, SelectPipe, token) == "Startup.DefaultRecovery" && !alias,
                "interrupted local-only intent is inspected again after the service appears");
            service.Claim = AgentClaim.Other;
            Require(await agent.SetAsync(true, SelectPipe, token) == "Error.PipeUnavailable" && !alias,
                "a local intent cannot acquire a different installation's protected pipe");
            Write(new(2, false, Pending: new(nonce, true, false, true, true, VerifiedTerminal: true)));
            Require(await agent.SetAsync(false, SelectPipe, token) is null && agent.Read() is { Enabled: false, Pending: null }
                && helper.Invocations == count, "a previously confirmed release can settle after the machine changes owners");
            service.Claim = AgentClaim.None;

            File.WriteAllText(path, """{"version":1,"enabled":true}""");
            service.State = new(true, 3, false, false);
            Require(await agent.CanResumeAsync(agent.Read()!, true, token),
                "a settled legacy claim with a stopped manual OpenSSH service can resume");
            File.WriteAllText(path, """{"version":1,"enabled":true,"before":{"exists":true,"start":2,"running":true}}""");
            Require(agent.Read() is { LegacyInterrupted: true } && await agent.SetAsync(false, SelectPipe, token) == "Startup.DefaultRecovery" &&
                count == helper.Invocations, "legacy user-writable SCM snapshots cannot drive machine changes");

            await CheckWireAsync(token);
        }
        finally
        {
            File.Delete(path);
            File.Delete(Path.Combine(directory.FullName, "opssh-agent-helper.exe"));
            directory.Delete();
        }
    }

    private static void CheckHelperIdentity(string root)
    {
        var file = Path.Combine(root, "opssh-agent-helper.exe");
        var content = "inert signature fixture"u8.ToArray();
        File.WriteAllBytes(file, content);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content));
        using (var pin = BundledServiceHelper.Open(file, hash))
        {
            Require(pin.ImagePath.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase),
                "consent resolves to the same local volume under either account");
            try
            {
                using var write = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                throw new InvalidOperationException("The pinned service helper remained writable.");
            }
            catch (IOException) { }
        }
        File.WriteAllText(file, "different inert data");
        try
        {
            using var pin = BundledServiceHelper.Open(file, hash);
            throw new InvalidOperationException("The tray accepted a helper from a different build.");
        }
        catch (InvalidDataException) { }
    }

    private static async Task CheckWireAsync(CancellationToken token)
    {
        var recorded = new List<string>();
        var writer = new StringWriter { NewLine = "\n" };
        using var input = new StringReader("ready\r\nstop\ndisable\npipe-on\nsave\nconfirm\ndone\n");
        var result = await ServiceTransaction.ExchangeAsync(input, writer, AgentServiceAction.Enable, (message, _) =>
        {
            recorded.Add(message);
            return Task.FromResult(true);
        }, token);
        Require(result == "done" && writer.ToString() == "enable\nok\nok\nok\nok\n" &&
            recorded.SequenceEqual(["ready", "stop", "disable", "pipe-on", "save", "confirm", "done"]), "bounded helper protocol");

        using var closedWindow = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var cancelInput = new StringReader("ready\nstop\npipe-on\nrollback\nundo-pipe-off\nundo-save\ncanceled\n");
        var cancelOutput = new StringWriter { NewLine = "\n" };
        var restored = new List<string>();
        var canceled = await ServiceTransaction.ExchangeAsync(cancelInput, cancelOutput, AgentServiceAction.Enable, (message, cleanup) =>
        {
            if (message == "stop") closedWindow.Cancel();
            if (message.StartsWith("undo-", StringComparison.Ordinal))
            {
                cleanup.ThrowIfCancellationRequested();
                restored.Add(message);
            }
            return Task.FromResult(true);
        }, closedWindow.Token);
        var replies = cancelOutput.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Require(canceled == "canceled" && replies.Count(value => value == "cancel") == 1 &&
            replies.Where(value => value != "cancel").SequenceEqual(["enable", "fail", "ok", "ok"]) &&
            restored.SequenceEqual(["undo-pipe-off", "undo-save"]), "window closure keeps the rollback channel alive");

        foreach (var stream in new[] { "ready\nunexpected\n", "ready\n" + new string('a', 65), "ready\npipe-" })
        {
            try
            {
                await ServiceTransaction.ExchangeAsync(new StringReader(stream), TextWriter.Null, AgentServiceAction.Enable,
                    (_, _) => Task.FromResult(true), token);
                throw new InvalidOperationException("Malformed helper traffic accepted.");
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { }
        }
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException("Default agent check failed: " + scenario);
    }

    private sealed class Inspector : IOpenSshService
    {
        internal OpenSshState State { get; set; } = new(true, 2, true, true);
        internal AgentClaim Claim { get; set; }
        internal bool Match { get; set; }
        internal bool Drift { get; set; }
        public bool Exists() => State.Exists;
        public Task<AgentEnvironment> InspectAsync(string? nonce, CancellationToken cancellation) => Task.FromResult(
            new AgentEnvironment(State, State.Running ? "inbox" : "none", Claim, Match, Claim == AgentClaim.Owned, Drift));
    }

    private sealed class Helper : IServiceTransaction
    {
        internal int Invocations { get; private set; }
        internal string Nonce { get; private set; } = "";
        internal AgentServiceAction Action { get; private set; }
        internal Func<bool, Func<string, CancellationToken, Task<bool>>, CancellationToken, Task<string>> Run { get; set; } = null!;
        public Task<string> RunAsync(string nonce, AgentServiceAction action, Func<string, CancellationToken, Task<bool>> message,
            CancellationToken token)
        {
            Invocations++;
            Nonce = nonce;
            Action = action;
            return Run(action == AgentServiceAction.Enable, message, token);
        }
    }
}
