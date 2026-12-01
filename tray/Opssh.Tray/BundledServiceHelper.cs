using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Opssh.Tray;

// The running tray pins the helper built for its own assembly across consent.
// Holding the file alone would still allow a containing directory to be renamed.
internal sealed class BundledServiceHelper : IDisposable
{
    private const string Name = "opssh-agent-helper.exe";
    private readonly List<SafeFileHandle> directories = [];
    private FileStream? image;
    internal string ImagePath { get; private set; } = "";

    internal static BundledServiceHelper Open()
    {
        var hash = typeof(BundledServiceHelper).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(item => item.Key == "OpsshServiceHelperSHA256")?.Value;
        return Open(Path.Combine(AppContext.BaseDirectory, Name), hash);
    }

    internal static BundledServiceHelper Open(string path, string? expectedHash)
    {
        if (expectedHash is not { Length: 64 } || !expectedHash.All(Uri.IsHexDigit))
            throw new InvalidDataException("The build has no service helper identity.");
        var pin = new BundledServiceHelper();
        try
        {
            using var initial = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var canonical = FinalPath(initial);
            // Volume GUIDs refer to the same local filesystem for both UAC identities.
            if (!canonical.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(canonical), Name, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The service helper is not a local application file.");
            var root = canonical.IndexOf("}\\", StringComparison.Ordinal);
            if (root < 0)
                throw new IOException("The service helper has no local volume.");
            var directory = canonical[..(root + 2)];
            var parts = canonical[(root + 2)..].Split('\\');
            foreach (var part in parts[..^1])
            {
                directory = Path.Combine(directory, part);
                // BACKUP_SEMANTICS | OPEN_REPARSE_POINT, no write/delete sharing.
                var handle = CreateFileW(directory, 0x80, 1, 0, 3, 0x02200000, 0);
                pin.directories.Add(handle);
                if (handle.IsInvalid || (File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0 ||
                    !string.Equals(FinalPath(handle), directory, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The service helper directory cannot be held.");
            }
            pin.image = new FileStream(canonical, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (pin.image.Length is < 1 or > 32 * 1024 * 1024 ||
                !string.Equals(FinalPath(pin.image.SafeFileHandle), canonical, StringComparison.OrdinalIgnoreCase) ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(pin.image), Convert.FromHexString(expectedHash)))
                throw new InvalidDataException("The service helper does not match this tray build.");
            pin.ImagePath = canonical;
            return pin;
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var result = new StringBuilder(32768);
        var count = GetFinalPathNameByHandleW(handle, result, (uint)result.Capacity, 1);
        if (count == 0 || count >= result.Capacity)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot resolve the service helper.");
        return result.ToString();
    }

    public void Dispose()
    {
        image?.Dispose();
        for (var i = directories.Count - 1; i >= 0; i--)
            directories[i].Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
}
