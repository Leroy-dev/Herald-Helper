using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace HeraldHelper.Infrastructure.Capture;

/// <summary>
/// Locates the Blackthorn BTUI realtime relay credentials on disk. The launcher's
/// CEF session stores the full window URLs (including btuiRelayUrl and
/// btuiRelayToken) in the Chromium History file; the relay token also sits in
/// btui-mvp.registry. Everything needed is plain file bytes — no process access.
/// </summary>
public static class BlackthornRelayDiscovery
{
    private static readonly Regex RelayUrlPattern = new(
        @"btuiRelayUrl=([^&\s""']+)", RegexOptions.Compiled);
    private static readonly Regex RelayCommandUrlPattern = new(
        @"btuiRelayCommandUrl=([^&\s""']+)", RegexOptions.Compiled);
    private static readonly Regex RelayTokenPattern = new(
        @"btuiRelayToken=([0-9a-fA-F]{16,128})", RegexOptions.Compiled);
    private static readonly Regex RegistryTokenPattern = new(
        @"[0-9a-fA-F]{64}", RegexOptions.Compiled);

    public sealed record Endpoint(Uri EventsUrl, Uri CommandsUrl, string Token);

    /// <summary>Try to discover the live relay endpoint for the running session.</summary>
    public static Endpoint? TryDiscover(string? btuiCefRoot = null)
    {
        var root = btuiCefRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Blackthorn", "btui-cef");
        if (!Directory.Exists(root))
        {
            return null;
        }

        foreach (var sessionDir in SessionDirs(root))
        {
            var endpoint = ReadFromHistory(sessionDir) ?? ReadFromRegistry(sessionDir);
            if (endpoint is not null)
            {
                return endpoint;
            }
        }
        // Fall through — the December-2026+ launcher keeps relay credentials in
        // process memory only, so the on-disk session files no longer exist.
        return null;
    }

    /// <summary>
    /// New-architecture discovery: scan the Blackthorn Launcher process memory for
    /// the btuiRelayUrl/btuiRelayCommandUrl/btuiRelayToken window-parameter blob.
    /// The launcher's relay runs on dynamic localhost ports (observed 59309/59310)
    /// since the BTUI overhaul; nothing is persisted to disk anymore. Reads only
    /// the launcher process — the game process is never touched here.
    /// </summary>
    public static Endpoint? TryDiscoverFromLauncherMemory()
    {
        foreach (var proc in Process.GetProcessesByName("Blackthorn Launcher"))
        {
            using (proc)
            {
                var endpoint = ScanProcessForEndpoint(proc.Id);
                if (endpoint is not null)
                {
                    return endpoint;
                }
            }
        }
        return null;
    }

    private static readonly Regex MemoryBlobPattern = new(
        @"btuiRelayUrl=([^&\s""']+)&btuiRelayCommandUrl=([^&\s""']+)&btuiRelayToken=([0-9a-fA-F]{16,128})",
        RegexOptions.Compiled);

    private static Endpoint? ScanProcessForEndpoint(int pid)
    {
        var handle = OpenProcess(0x0410, false, pid); // QUERY_INFORMATION | VM_READ
        if (handle == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var needle = Encoding.ASCII.GetBytes("btuiRelayUrl=");
            long addr = 0;
            while (true)
            {
                if (VirtualQueryEx(handle, new IntPtr(addr), out var mbi, Marshal.SizeOf<MemoryBasicInformation>()) == 0)
                {
                    break;
                }
                var next = mbi.BaseAddress + mbi.RegionSize;
                if (mbi.State == 0x1000 && (mbi.Protect & 0x66) != 0 && (mbi.Protect & 0x100) == 0 &&
                    mbi.Type != 0x1000000 && mbi.RegionSize > 0 && mbi.RegionSize <= 256 << 20)
                {
                    var buf = new byte[mbi.RegionSize];
                    if (ReadProcessMemory(handle, new IntPtr(mbi.BaseAddress), buf, buf.Length, out var got) && got > 0)
                    {
                        var end = got == buf.Length ? buf.Length : got;
                        for (var i = 0; i + needle.Length <= end; i++)
                        {
                            var eq = true;
                            for (var j = 0; j < needle.Length; j++)
                            {
                                if (buf[i + j] != needle[j]) { eq = false; break; }
                            }
                            if (!eq)
                            {
                                continue;
                            }
                            // Read forward as printable ASCII — the blob is a single URL-query run.
                            var sb = new StringBuilder();
                            for (var k = i; k < Math.Min(i + 260, end); k++)
                            {
                                var c = buf[k];
                                if (c is >= 32 and < 127) sb.Append((char)c); else break;
                            }
                            var match = MemoryBlobPattern.Match(sb.ToString());
                            if (!match.Success)
                            {
                                continue;
                            }
                            var relayBase = Uri.UnescapeDataString(match.Groups[1].Value).TrimEnd('/');
                            var commandBase = Uri.UnescapeDataString(match.Groups[2].Value).TrimEnd('/');
                            return new Endpoint(
                                new Uri($"{relayBase}/events"),
                                new Uri($"{commandBase}/commands"),
                                match.Groups[3].Value);
                        }
                    }
                }
                if (next <= addr)
                {
                    break;
                }
                addr = next;
            }
        }
        finally
        {
            CloseHandle(handle);
        }
        return null;
    }

    private static IEnumerable<string> SessionDirs(string root)
    {
        // Newest session first — stale sessions from earlier runs linger on disk.
        return Directory.GetDirectories(root, "*", SearchOption.AllDirectories)
            .Where(d => Path.GetFileName(Path.GetDirectoryName(d)!) == "sessions")
            .OrderByDescending(Directory.GetLastWriteTimeUtc);
    }

    private static Endpoint? ReadFromHistory(string sessionDir)
    {
        var history = Path.Combine(sessionDir, "cef-cache", "Default", "History");
        if (!File.Exists(history))
        {
            return null;
        }

        string text;
        try
        {
            using var stream = new FileStream(history, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            text = Encoding.Latin1.GetString(ms.ToArray());
        }
        catch (IOException)
        {
            return null;
        }

        var token = RelayTokenPattern.Match(text);
        var relay = RelayUrlPattern.Match(text);
        if (!token.Success || !relay.Success)
        {
            return null;
        }

        var relayBase = Uri.UnescapeDataString(relay.Groups[1].Value).TrimEnd('/');
        var commandBase = RelayCommandUrlPattern.Match(text) is { Success: true } cmd
            ? Uri.UnescapeDataString(cmd.Groups[1].Value).TrimEnd('/')
            : relayBase;
        return new Endpoint(
            new Uri($"{relayBase}/events"),
            new Uri($"{commandBase}/commands"),
            token.Groups[1].Value);
    }

    private static Endpoint? ReadFromRegistry(string sessionDir)
    {
        var registry = Path.Combine(sessionDir, "btui-mvp.registry");
        if (!File.Exists(registry))
        {
            return null;
        }

        try
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(registry));
            var token = RegistryTokenPattern.Match(text);
            if (!token.Success)
            {
                return null;
            }
            // Registry carries the token but not the ports — use the observed defaults.
            return new Endpoint(
                new Uri("http://127.0.0.1:60124/events"),
                new Uri("http://127.0.0.1:60125/commands"),
                token.Value);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Full discovery chain: legacy on-disk session files first (cheap),
    /// then the launcher-process memory scan used by the post-overhaul architecture.
    /// NOTE: the memory scan walks several hundred MB — never call this on a hot
    /// path; use <see cref="BackgroundDiscovery"/> for polling integration.</summary>
    public static Endpoint? TryDiscoverAny(string? btuiCefRoot = null) =>
        TryDiscover(btuiCefRoot) ?? TryDiscoverFromLauncherMemory();

    /// <summary>
    /// Poll-safe discovery facade: the cheap on-disk probe runs inline, while the
    /// expensive launcher memory scan happens on a background task (at most one at
    /// a time, 60s apart). Returns null until a scan completes successfully.
    /// </summary>
    public sealed class BackgroundDiscovery
    {
        private readonly object _sync = new();
        private Endpoint? _endpoint;
        private Task? _scan;
        private DateTime _lastAttempt = DateTime.MinValue;

        public Endpoint? Discover()
        {
            lock (_sync)
            {
                if (_endpoint is not null)
                {
                    return _endpoint;
                }
                var fileBased = TryDiscover();
                if (fileBased is not null)
                {
                    _endpoint = fileBased;
                    return _endpoint;
                }
                var scanDone = _scan is null || _scan.IsCompleted;
                if (scanDone && DateTime.UtcNow - _lastAttempt > TimeSpan.FromSeconds(60))
                {
                    _lastAttempt = DateTime.UtcNow;
                    _scan = Task.Run(() =>
                    {
                        var ep = TryDiscoverFromLauncherMemory();
                        if (ep is not null)
                        {
                            lock (_sync)
                            {
                                _endpoint = ep;
                            }
                        }
                    });
                }
                return null;
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, int len, out int read);
    [DllImport("kernel32.dll")]
    private static extern int VirtualQueryEx(IntPtr h, IntPtr addr, out MemoryBasicInformation mbi, int len);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public long BaseAddress;
        public long AllocationBase;
        public int AllocationProtect;
        public short PartitionId;
        public long RegionSize;
        public int State;
        public int Protect;
        public int Type;
    }
}
