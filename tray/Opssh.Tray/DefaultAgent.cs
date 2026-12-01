using System.ComponentModel;
using System.Security;
using System.Text.Json;

namespace Opssh.Tray;

internal enum DefaultAgentStage
{
    Checking,
    StoppingOpenSsh,
    DisablingOpenSsh,
    ReservingPipe,
    ReleasingPipe,
    ConfiguringOpenSsh,
    StartingOpenSsh,
    OpenSshAbsent,
    Saving,
    RollingBack,
    RollingBackAfterFailure
}

internal sealed class DefaultAgent(IOpenSshService service, string path, IServiceTransaction authorization)
{
    internal sealed record Intent(string Nonce, bool From, bool To, bool FromMachine, bool Machine, bool VerifiedTerminal = false);
    internal sealed record Journal(int Version, bool Enabled, bool Machine = false, Intent? Pending = null,
        bool Legacy = false, bool LegacyInterrupted = false);

    internal static DefaultAgent ForCurrentUser() => new(new OpenSshService(),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "opssh", "system-agent.json"),
        new ServiceTransaction());

    internal Journal? Read()
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length is < 1 or > 4096)
                return null;
            using var document = JsonDocument.Parse(input);
            var root = document.RootElement;
            var version = root.GetProperty("version").GetInt32();
            if (version == 1)
            {
                // v1 service snapshots lived in user-writable storage. They can
                // indicate that recovery is needed but cannot authorize SCM changes.
                var interrupted = root.TryGetProperty("before", out var before) && before.ValueKind != JsonValueKind.Null ||
                    root.TryGetProperty("mutatingService", out var mutating) && mutating.GetBoolean();
                return new Journal(2, root.GetProperty("enabled").GetBoolean(), Legacy: true, LegacyInterrupted: interrupted);
            }
            if (version != 2 || !root.TryGetProperty("enabled", out _))
                return null;
            var state = root.Deserialize<Journal>(Protocol.Json);
            if (state?.Pending is { } intent && (!Guid.TryParseExact(intent.Nonce, "N", out var id) ||
                id.ToString("N") != intent.Nonce || intent.From == intent.To || state.Legacy || state.LegacyInterrupted ||
                intent.VerifiedTerminal && (!intent.Machine || state.Enabled != intent.To)))
                return null;
            return state;
        }
        catch (FileNotFoundException) { return new(2, false); }
        catch (DirectoryNotFoundException) { return new(2, false); }
        catch (Exception ex) when (IsFailure(ex) || ex is JsonException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    internal bool RequiresElevation(bool enable)
    {
        if (ServiceTransaction.IsElevated())
            return false;
        try
        {
            var state = Read();
            return state is not null && (state.Pending?.Machine == true ||
                state.Enabled != enable && (state.Machine || service.Exists()));
        }
        catch (Exception ex) when (IsFailure(ex)) { return true; }
    }

    internal async Task<bool> CanResumeAsync(Journal state, bool hasStartup, CancellationToken cancellation)
    {
        if (!hasStartup || !state.Enabled || state.Pending is not null || state.LegacyInterrupted)
            return false;
        try
        {
            return CanAcquireSavedPipe(state, await service.InspectAsync(null, cancellation));
        }
        catch (Exception ex) when (IsFailure(ex)) { return false; }
    }

    private static bool Unclaimed(AgentEnvironment observed) =>
        observed.Claim == AgentClaim.None || observed is { Claim: AgentClaim.Released, Confirmed: true };

    private static bool CanAcquireSavedPipe(Journal state, AgentEnvironment observed)
    {
        if (observed.Pipe is not ("none" or "self") || observed.Drift)
            return false;
        if (state.Machine)
            return observed is { Claim: AgentClaim.Owned, Confirmed: true };
        return Unclaimed(observed) && (!observed.Service.Exists || state.Legacy && observed.Service is { Start: 4, Running: false });
    }

    internal async Task<string?> SetAsync(bool enabled, Func<bool, CancellationToken, Task<bool>> alias,
        CancellationToken cancellation, Action<DefaultAgentStage>? report = null)
    {
        report?.Invoke(DefaultAgentStage.Checking);
        var before = Read();
        if (before is null)
            return "Error.ConfigurationWrite";
        if (before.LegacyInterrupted || before.Pending is { } outstanding && outstanding.To != enabled)
            return "Startup.DefaultRecovery";

        Intent? pending = before.Pending;
        var prepared = pending is not null;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var observed = await service.InspectAsync(pending?.Nonce, cancellation);
            if (pending is { VerifiedTerminal: true, To: false } completed &&
                !(observed is { Claim: AgentClaim.Released, Match: true, Confirmed: false }))
            {
                // A different owner may acquire only after the previous release is durable.
                // This finalizes just our saved preference and never changes a service or pipe.
                if (observed.Match && observed.Claim != AgentClaim.Released)
                    return "Startup.DefaultRecovery";
                Save(new(2, completed.To));
                return null;
            }
            if (observed.Claim == AgentClaim.Other)
                return "Error.PipeUnavailable";
            if (observed.Claim == AgentClaim.Pending && (pending is null || !observed.Match) ||
                observed is { Claim: AgentClaim.Released, Confirmed: false } && !observed.Match)
                return "Startup.DefaultRecovery";
            if (pending is null)
            {
                if (observed.Drift || observed is { Claim: AgentClaim.Owned, Confirmed: false })
                    return "Startup.DefaultRecovery";
                if (enabled == before.Enabled)
                {
                    if (enabled && !CanAcquireSavedPipe(before, observed))
                        return "Startup.DefaultRecovery";
                    report?.Invoke(enabled ? DefaultAgentStage.ReservingPipe : DefaultAgentStage.ReleasingPipe);
                    return await alias(enabled, cancellation) ? null : "Error.PipeUnavailable";
                }
                var current = observed.Service;
                if (enabled && current is { Automatic: true, Running: false })
                    return "Startup.OpenSshStopped";
                if (enabled && observed.Pipe != "none" && !(observed.Pipe == "inbox" && current is { Automatic: true, Running: true }))
                    return "Error.PipeUnavailable";
                pending = new Intent(Guid.NewGuid().ToString("N"), before.Enabled, enabled, before.Machine,
                    current.Exists || before.Machine || !Unclaimed(observed));
            }
            var intent = pending;
            var original = new Journal(2, intent.From, intent.FromMachine);
            var target = new Journal(2, intent.To, intent.Machine && intent.To);

            bool Store(Journal state)
            {
                try { Save(state); return true; }
                catch (Exception ex) when (IsFailure(ex)) { return false; }
            }

            if (!intent.Machine)
            {
                if (!Unclaimed(observed) || observed.Service.Exists || observed.Drift || observed.Pipe is "other" or "inbox")
                    return "Startup.DefaultRecovery";
                // Local-only interrupted writes can be undone without privileged input.
                if (!Store(original with { Pending = intent }))
                    return "Error.ConfigurationWrite";
                prepared = true;
                try
                {
                    if (enabled) report?.Invoke(DefaultAgentStage.OpenSshAbsent);
                    report?.Invoke(enabled ? DefaultAgentStage.ReservingPipe : DefaultAgentStage.ReleasingPipe);
                    if (!await alias(enabled, cancellation))
                        throw new IOException("The default pipe did not change.");
                    if (!enabled) report?.Invoke(DefaultAgentStage.OpenSshAbsent);
                    report?.Invoke(DefaultAgentStage.Saving);
                    if (Store(target))
                        return null;
                }
                catch (Exception ex) when (IsFailure(ex)) { }
                report?.Invoke(DefaultAgentStage.RollingBackAfterFailure);
                using var rollback = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                return await alias(intent.From, rollback.Token) && Store(original)
                    ? cancellation.IsCancellationRequested ? "Error.Canceled" : "Startup.DefaultChangeFailed"
                    : "Startup.DefaultRecovery";
            }

            var saved = before.Pending is not null && before.Enabled == intent.To;
            var outcome = await authorization.RunAsync(intent.Nonce, enabled, HandleAsync, cancellation);
            if (outcome == "done")
                return null;
            if (outcome == "pending")
                return "Startup.DefaultRecovery";
            if (before.Pending is not null && outcome is "busy" or "occupied" or "canceled" or "stopped-auto")
                return "Startup.DefaultRecovery";
            if (prepared && !Store(original))
                return "Startup.DefaultRecovery";
            return outcome switch
            {
                "busy" => "Error.Busy",
                "occupied" => "Error.PipeUnavailable",
                "stopped-auto" => "Startup.OpenSshStopped",
                "canceled" => "Error.Canceled",
                "write-failed" => "Error.ConfigurationWrite",
                _ => "Startup.DefaultChangeFailed"
            };

            async Task<bool> HandleAsync(string step, CancellationToken token)
            {
                switch (step)
                {
                    case "ready":
                        if (prepared) return true;
                        prepared = Store(original with { Pending = intent });
                        return prepared;
                    case "pipe-on": case "pipe-off":
                        var on = step == "pipe-on";
                        report?.Invoke(on ? DefaultAgentStage.ReservingPipe : DefaultAgentStage.ReleasingPipe);
                        return await alias(on, token);
                    case "undo-pipe-on": case "undo-pipe-off":
                        return await alias(step == "undo-pipe-on", token);
                    case "save":
                        report?.Invoke(DefaultAgentStage.Saving);
                        saved = Store(target with { Pending = intent });
                        return saved;
                    case "undo-save":
                        saved = false;
                        return Store(original with { Pending = intent });
                    case "confirm":
                        return saved && Store(target with { Pending = intent with { VerifiedTerminal = true } });
                    case "done":
                        return saved && Store(target);
                    default:
                        var stage = step switch
                        {
                            "stop" => DefaultAgentStage.StoppingOpenSsh,
                            "disable" => DefaultAgentStage.DisablingOpenSsh,
                            "automatic" => DefaultAgentStage.ConfiguringOpenSsh,
                            "start" => DefaultAgentStage.StartingOpenSsh,
                            "absent" => DefaultAgentStage.OpenSshAbsent,
                            "rollback" => DefaultAgentStage.RollingBackAfterFailure,
                            _ => throw new InvalidDataException("Unexpected service progress.")
                        };
                        report?.Invoke(stage);
                        return true;
                }
            }
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            if (prepared)
                return "Startup.DefaultRecovery";
            return ex is OperationCanceledException or Win32Exception { NativeErrorCode: 1223 }
                ? "Error.Canceled" : "Startup.DefaultNotStarted";
        }
    }

    private void Save(Journal journal)
    {
        var directory = Path.GetDirectoryName(path);
        if (!Path.IsPathFullyQualified(path) || directory is null)
            throw new IOException("The default agent settings path is invalid.");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".agent-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, journal, Protocol.Json);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (IsFailure(ex)) { }
        }
    }

    private static bool IsFailure(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or SecurityException or Win32Exception or OperationCanceledException or
        TimeoutException or InvalidOperationException or System.Text.DecoderFallbackException;
}
