using System;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.Principal;
using System.Text;
using System.Threading;

internal sealed class MaintenanceRequest
{
    internal string Product, Scope, Sid, Nonce, InstallId;
    internal int Broker;

    internal static bool Hex(string text, int length)
    {
        if (text == null || text.Length != length) return false;
        foreach (char c in text) if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
        return true;
    }

    internal static MaintenanceRequest Parse(string text)
    {
        if (text == null || text.Length > 400) throw new InvalidDataException();
        string[] parts = text.Split(' ');
        Guid product;
        if (parts.Length != 5 || !Guid.TryParseExact(parts[0], "B", out product) ||
            (parts[1] != "user" && parts[1] != "machine") || parts[2].Length < 5 || parts[2].Length > 184 ||
            new SecurityIdentifier(parts[2]).Value != parts[2] || !Hex(parts[3], 32) || !Hex(parts[4], 64))
            throw new InvalidDataException("Invalid maintenance binding.");
        return new MaintenanceRequest { Product = product.ToString("B").ToUpperInvariant(), Scope = parts[1],
            Sid = parts[2], Nonce = parts[3], InstallId = parts[4] };
    }

    internal string Arguments { get { return String.Join(" ", Product, Scope, Sid, Nonce, InstallId); } }

    internal int Run(MaintenanceImage image, string verb)
    {
        if (verb != "inspect" && verb != "prepare" && verb != "commit" && verb != "rollback" && verb != "cleanup" && verb != "ready")
            throw new InvalidOperationException();
        return image.Run(Broker > 0 && verb != "inspect" ? "signal " + verb + " " + Nonce + " " +
            Broker.ToString(CultureInfo.InvariantCulture) : verb + " " + Arguments, verb == "ready" ? 20000 : 100000);
    }
}

// DoAction cannot deliver MsiProcessMessage. The final button wakes the original
// client directly. Each reply belongs to a single request, including a late UAC decision.
internal sealed class ConsentHandoff : IDisposable
{
    private const int Size = 16384;
    private const int Result = Size - 8;
    private readonly MemoryMappedFile section;
    private readonly MemoryMappedViewAccessor data;
    private readonly string name;

    private static string Name(string sessionId)
    {
        Guid id;
        if (!Guid.TryParseExact(sessionId, "N", out id)) throw new InvalidDataException();
        return @"Local\opssh.install.consent." + id.ToString("N");
    }

    internal static EventWaitHandle Listen(string sessionId)
    {
        bool created;
        var wake = new EventWaitHandle(false, EventResetMode.AutoReset, Name(sessionId) + ".request", out created);
        if (created) return wake;
        wake.Dispose();
        throw new IOException("An installer request is already active.");
    }

    internal ConsentHandoff(string sessionId, bool create)
    {
        name = Name(sessionId);
        section = create ? MemoryMappedFile.CreateNew(name, Size) : MemoryMappedFile.OpenExisting(name);
        try { data = section.CreateViewAccessor(0, Size); }
        catch { section.Dispose(); throw; }
    }

    private string ReplyName(string nonce)
    {
        if (!MaintenanceRequest.Hex(nonce, 32)) throw new InvalidDataException();
        return name + ".reply." + nonce;
    }

    internal bool Request(string nonce)
    {
        bool created;
        using (var reply = new EventWaitHandle(false, EventResetMode.AutoReset, ReplyName(nonce), out created))
        using (var wake = EventWaitHandle.OpenExisting(name + ".request"))
        {
            if (!created) return false;
            wake.Set();
            return reply.WaitOne(TimeSpan.FromMinutes(8));
        }
    }

    internal bool Answer(string nonce)
    {
        try { using (var reply = EventWaitHandle.OpenExisting(ReplyName(nonce))) return reply.Set(); }
        catch (WaitHandleCannotBeOpenedException) { return false; }
    }

    internal void Write(MaintenanceRequest request, string path)
    {
        if (path.Length > 4096 || path.IndexOf('\n') >= 0) throw new InvalidDataException();
        byte[] body = Encoding.UTF8.GetBytes(request.Arguments + "\n" + path);
        if (body.Length > Result - 4) throw new InvalidDataException();
        data.Write(0, body.Length);
        data.WriteArray(4, body, 0, body.Length);
        SetResult(3, 0);
    }

    internal MaintenanceRequest Read(out string path)
    {
        int length = data.ReadInt32(0);
        if (length < 1 || length > Result - 4) throw new InvalidDataException();
        byte[] body = new byte[length];
        data.ReadArray(4, body, 0, length);
        string[] parts = new UTF8Encoding(false, true).GetString(body).Split('\n');
        if (parts.Length != 2 || parts[1].Length > 4096) throw new InvalidDataException();
        path = parts[1];
        return MaintenanceRequest.Parse(parts[0]);
    }

    internal void SetResult(int decision, int pid) { data.Write(Result + 4, pid); data.Write(Result, decision); }
    internal int Decision { get { return data.ReadInt32(Result); } }
    internal int Broker { get { return data.ReadInt32(Result + 4); } }
    public void Dispose() { data.Dispose(); section.Dispose(); }
}
