using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace WorkStation;

// Only remember windows observed during a launch. No desktop polling when idle.
internal static class ProjectWindows
{
    private sealed record Launch(string Title, HashSet<IntPtr> Before, string Marker)
    {
        public bool Ambiguous;
        public IntPtr Window;
        public int ProcessId;
        public long Started;
    }
    private static readonly Dictionary<string, Launch> Tracked = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    private static string Key(ProjectItem item)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.Target));
        return item.Kind + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
    }

    private static string Name(ProjectItem item)
    {
        string title = Path.GetFileName(Path.TrimEndingDirectorySeparator(item.Target));
        return title.EndsWith(".code-workspace",StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(title) : title;
    }

    private static string ExpectedTitle(ProjectItem item, string marker)
    {
        string name = Name(item);
        if (item.Kind != "Terminal") return name;
        string label = string.Concat(name.Where(c => !char.IsControl(c) && c != ';').Take(36));
        return $"WS {marker} · {label}";
    }

    // The on-disk cache contains neither the project path nor any text read from a window.
    private sealed record Saved(string Key, long Handle, int Pid, long Started, string Marker);
    private static readonly object Storage = new();
    private static bool _loaded;
    private static string Cache
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);
            if (!Path.IsPathFullyQualified(local)) throw new IOException();
            return Path.Combine(local, "WorkStation", "windows.json");
        }
    }

    // All disk and process access runs on a requesting worker. The short in-memory lock never waits for I/O.
    private static void Load()
    {
        lock (Storage)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string path = Cache;
                if (!File.Exists(path)) return;
                Saved?[] records;
                using (var file = File.OpenRead(path))
                {
                    if (file.Length > 65536) throw new JsonException();
                    records = JsonSerializer.Deserialize<Saved?[]>(file) ?? throw new JsonException();
                }
                int kept = 0;
                // Reject conflicting mappings instead of guessing which project owns a handle.
                var distinct = records.OfType<Saved>().GroupBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() == 1).Select(g => g.First()).GroupBy(s => s.Handle)
                    .Where(g => g.Count() == 1).Select(g => g.First()).TakeLast(128);
                foreach (var saved in distinct)
                {
                    if (saved.Key == null || saved.Marker == null || saved.Handle <= 0 ||
                        (IntPtr.Size == 4 && saved.Handle > int.MaxValue)) continue;
                    int split = saved.Key.IndexOf('|');
                    if (split < 0 || saved.Key.Length != split + 65 || !saved.Key[(split + 1)..].All(char.IsAsciiHexDigit))
                        continue;
                    string kind = saved.Key[..split];
                    if (kind is not ("Code" or "Terminal") || saved.Marker.Length != (kind == "Terminal" ? 6 : 0) ||
                        !saved.Marker.All(char.IsAsciiHexDigit)) continue;
                    var hwnd = new IntPtr(saved.Handle);
                    if (!Identity(hwnd, kind, out int pid, out long started) || pid != saved.Pid || started != saved.Started)
                        continue;
                    // The caller must still present the full matching path and pass the live title check in Find.
                    lock (Gate) Tracked[saved.Key] = new("", [], saved.Marker)
                        { Window = hwnd, ProcessId = pid, Started = started };
                    kept++;
                }
                if (kept != records.Length) Save();
            }
            catch (JsonException) { Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
    }

    private static void Save()
    {
        lock (Storage)
        {
            Saved[] records;
            lock (Gate)
            {
                var windows = Tracked.Where(pair => pair.Value.Window != IntPtr.Zero).ToArray();
                foreach (var pair in windows.Take(windows.Length - 128)) Tracked.Remove(pair.Key);
                records = windows.TakeLast(128)
                    .Select(pair => new Saved(pair.Key, pair.Value.Window.ToInt64(), pair.Value.ProcessId,
                        pair.Value.Started, pair.Value.Marker)).ToArray();
            }
            try
            {
                string path = Cache;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(records));
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
    }

    internal static bool IsStarting(ProjectItem item)
    {
        if (item.Kind is not ("Code" or "Terminal") || !Path.IsPathFullyQualified(item.Target)) return false;
        try
        {
            var key = Key(item);
            lock (Gate) return Tracked.TryGetValue(key, out var launch) && launch.Window == IntPtr.Zero;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    // Only called on a worker after TryFocus has ruled out an existing window.
    internal static void Start(ProjectItem item, ProcessStartInfo info)
    {
        Load();
        var key = Key(item);
        string marker = item.Kind == "Terminal" ? Guid.NewGuid().ToString("N")[..6] : "";
        var title = ExpectedTitle(item, marker);
        if (item.Kind == "Terminal")
        {
            // A per-launch marker avoids guessing which shell owns a given directory.
            info.ArgumentList.Clear();
            foreach (string arg in new[] { "-w", "new", "new-tab", "--title", title,
                "--suppressApplicationTitle", "-d", "." }) info.ArgumentList.Add(arg);
        }
        var launch = new Launch(title, item.Kind == "Code" ? Candidates("Code").ToHashSet() : [], marker);
        lock (Gate)
        {
            // An earlier launch can still be handing off to the real process. Don't start it twice.
            if (Tracked.ContainsKey(key)) return;
            if (item.Kind == "Code")
                foreach (var (otherKey, other) in Tracked)
                    if (other.Window == IntPtr.Zero && otherKey.StartsWith("Code|", StringComparison.Ordinal) &&
                        other.Title.Equals(title, StringComparison.OrdinalIgnoreCase))
                        other.Ambiguous = launch.Ambiguous = true;
            Tracked.Add(key, launch);
        }
        try { Process.Start(info)?.Dispose(); }
        catch { ForgetPending(); throw; }
        _ = Capture();

        void ForgetPending()
        {
            lock (Gate)
                if (launch.Window == IntPtr.Zero && Tracked.GetValueOrDefault(key) == launch) Tracked.Remove(key);
        }

        async Task Capture()
        {
            try
            {
                foreach (int delay in new[]{250,750,1600,2800})
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    lock (Gate) if (launch.Ambiguous) continue;
                    var hits = Candidates(item.Kind).Where(h => !launch.Before.Contains(h) &&
                        Matches(h,item.Kind,launch.Title)).Take(2).ToArray();
                    if (hits.Length > 1) { lock (Gate) launch.Ambiguous = true; continue; }
                    if (hits.Length != 1 || !Identity(hits[0], item.Kind, out int pid, out long started)) continue;
                    lock (Gate)
                    {
                        // Another workspace with the same name may have started during enumeration.
                        if (launch.Ambiguous || Tracked.GetValueOrDefault(key) != launch) continue;
                        launch.ProcessId = pid;
                        launch.Started = started;
                        launch.Window = hits[0];
                        launch.Before.Clear();
                    }
                    Save();
                    return;
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally { ForgetPending(); }
        }
    }

    internal static bool IsOpen(ProjectItem item) => Find(item) != IntPtr.Zero;
    internal static bool TryFocus(ProjectItem item)
    {
        var handle = Find(item);
        if (handle == IntPtr.Zero) return false;
        if (IsIconic(handle)) ShowWindowAsync(handle,9);
        if (!SetForegroundWindow(handle)) FlashWindow(handle,true);
        return true;
    }

    private static IntPtr Find(ProjectItem item)
    {
        if (item.Kind is not ("Code" or "Terminal" or "Folder") || !Path.IsPathFullyQualified(item.Target)) return IntPtr.Zero;
        try
        {
            if (item.Kind == "Folder") return FindFolder(item.Target);
            Load();
            var key = Key(item);
            Launch? launch;
            lock (Gate) launch = Tracked.GetValueOrDefault(key);
            if (launch == null || launch.Window == IntPtr.Zero) return IntPtr.Zero;
            IntPtr hwnd = launch.Window;
            if (Identity(hwnd, item.Kind, out int pid, out long started) && pid == launch.ProcessId &&
                started == launch.Started && Matches(hwnd, item.Kind, ExpectedTitle(item, launch.Marker))) return hwnd;
            lock (Gate) if (Tracked.GetValueOrDefault(key) == launch) Tracked.Remove(key);
            Save();
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { }
        return IntPtr.Zero;
    }

    private static bool Identity(IntPtr hwnd, string kind, out int pid, out long started)
    {
        started = 0;
        GetWindowThreadProcessId(hwnd,out pid);
        if (!IsWindowVisible(hwnd) || pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.ProcessName.Equals(kind == "Code" ? "Code" : "WindowsTerminal", StringComparison.OrdinalIgnoreCase))
                return false;
            started = p.StartTime.ToFileTimeUtc();
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    private static bool Matches(IntPtr hwnd, string kind, string expected)
    {
        if (expected.Length == 0) return false;
        var title = new StringBuilder(768);
        if (GetWindowTextW(hwnd,title,title.Capacity) <= 0) return false;
        var current = title.ToString();
        if (kind == "Terminal") return current.Equals(expected,StringComparison.Ordinal);
        string[] parts = current.Split(" - ",StringSplitOptions.TrimEntries);
        return parts.Length > 1 && parts[^1].StartsWith("Visual Studio Code",StringComparison.OrdinalIgnoreCase)
            && (parts[^2].Equals(expected,StringComparison.OrdinalIgnoreCase) ||
                parts[^2].Equals(expected+" (Workspace)",StringComparison.OrdinalIgnoreCase) ||
                parts[^2].Equals(expected+" (工作区)",StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<int> ProcessIds(string name)
    {
        var ids = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName(name))
        {
            using (p) ids.Add(p.Id);
        }
        return ids;
    }

    private static List<IntPtr> Candidates(string kind)
    {
        var result = new List<IntPtr>();
        var ids = ProcessIds(kind=="Code" ? "Code" : "WindowsTerminal");
        if (ids.Count == 0) return result;
        EnumWindows((hwnd,_) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd,out int pid);
            if (ids.Contains(pid)) result.Add(hwnd);
            return true;
        },IntPtr.Zero);
        return result;
    }

    // Explorer COM can stop responding. Limit it to a single read-only lookup and share its deadline.
    private sealed record FolderProbe(string Path, long Started, Task<IntPtr> Result);
    private static FolderProbe? _folder;

    private static IntPtr FindFolder(string path)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        FolderProbe probe;
        lock (Gate)
        {
            if (_folder == null || _folder.Result.IsCompleted)
                _folder = new(target, Stopwatch.GetTimestamp(), Task.Run(() => FolderWindow(target)));
            probe = _folder;
        }
        if (!probe.Path.Equals(target, StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
        var budget = TimeSpan.FromMilliseconds(320);
        var remaining = budget - Stopwatch.GetElapsedTime(probe.Started);
        if (remaining <= TimeSpan.Zero) return IntPtr.Zero;
        try
        {
            var result = probe.Result.WaitAsync(remaining).GetAwaiter().GetResult();
            // Only the requesting thread can focus a window, and never on a late result.
            return Stopwatch.GetElapsedTime(probe.Started) <= budget ? result : IntPtr.Zero;
        }
        catch (Exception e) when (e is TimeoutException or COMException or InvalidComObjectException)
        { return IntPtr.Zero; }
    }

    // Match a folder by its actual shell location. A multi-tab frame with different paths is ambiguous.
    private static IntPtr FolderWindow(string target)
    {
        // Plain IDispatch avoids initializing the dynamic C# binder for an occasional Shell lookup.
        static object? Read(object source, string member, params object[] args) =>
            source.GetType().InvokeMember(member, BindingFlags.Public | BindingFlags.Instance |
                BindingFlags.InvokeMethod | BindingFlags.GetProperty, null, source, args);
        object? shell = null, windows = null;
        try
        {
            var explorers = ProcessIds("explorer");
            if (explorers.Count == 0) return IntPtr.Zero;
            if (Type.GetTypeFromProgID("Shell.Application") is not { } type) return IntPtr.Zero;
            shell = Activator.CreateInstance(type);
            if (shell is null) return IntPtr.Zero;
            windows = Read(shell, "Windows");
            if (windows is null) return IntPtr.Zero;
            var matches = new HashSet<IntPtr>();
            var other = new HashSet<IntPtr>();
            int count = Convert.ToInt32(Read(windows, "Count"));
            for (int i = 0; i < count; i++)
            {
                object? w = null;
                try
                {
                    w = Read(windows, "Item", i);
                    if (w is null) continue;
                    IntPtr handle = new(Convert.ToInt64(Read(w, "HWND")));
                    GetWindowThreadProcessId(handle, out int pid);
                    if (!explorers.Contains(pid) || !IsWindowVisible(handle)) continue;
                    if (Uri.TryCreate(Read(w, "LocationURL") as string, UriKind.Absolute,out var url) && url.IsFile &&
                        string.Equals(Path.TrimEndingDirectorySeparator(url.LocalPath),target,StringComparison.OrdinalIgnoreCase))
                        matches.Add(handle);
                    else other.Add(handle);
                }
                finally { if (w is not null) Marshal.ReleaseComObject(w); }
            }
            return matches.FirstOrDefault(h => !other.Contains(h));
        }
        catch (Exception e) when (e is COMException or InvalidOperationException or InvalidCastException or
            MissingMemberException or TargetInvocationException or InvalidComObjectException or
            FormatException or OverflowException or System.ComponentModel.Win32Exception)
        { return IntPtr.Zero; }
        finally
        {
            if (windows is not null) Marshal.ReleaseComObject(windows);
            if (shell is not null) Marshal.ReleaseComObject(shell);
        }
    }

    private delegate bool WindowVisitor(IntPtr hwnd, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visit, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern int GetWindowTextW(IntPtr hwnd,StringBuilder buffer,int length);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd,int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool FlashWindow(IntPtr hwnd,bool invert);
}
