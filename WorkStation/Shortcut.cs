using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WorkStation;

internal sealed class Shortcut
{
    private string _name = "", _alias = "";
    private string? _initials;
    private int[] _positions = [];
    private string[]? _aliases;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get => _name; set { _name = value; _initials = null; } }
    public string Kind { get; set; } = "Project";
    public string Target { get; set; } = "";
    public string Alias { get => _alias; set { _alias = value; _aliases = null; } }
    public bool Pinned { get; set; }
    public DateTimeOffset? LastUsed { get; set; }
    public string Web { get; set; } = "";
    public bool Editor { get; set; } = true;
    public bool Terminal { get; set; } = true;
    public bool Explorer { get; set; }
    public string Workspace { get; set; } = "";
    public string TerminalDir { get; set; } = "";
    public string LayoutLink { get; set; } = "";
    public Dictionary<string, string>? ProjectModes { get; set; }
    public ProjectSession? LastSession { get; set; }
    public ProjectSession? LastComplete { get; set; }

    internal void RememberSession(List<ProjectItem> opened, bool partial)
    {
        if (opened.Count == 0) return;
        if (!partial) LastComplete = null;
        else if (LastSession is { Partial: false }) LastComplete = LastSession;
        LastSession = new(DateTimeOffset.Now,[.. opened],partial);
    }
    public string Hotkey { get; set; } = "";
    public List<ActionStep> Steps { get; set; } = [];

    private string[] Links() => Web.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    internal string ProjectMode(string key)
    {
        if (ProjectModes != null && ProjectModes.TryGetValue(key, out var mode))
            return mode is "Auto" or "Manual" or "Layout" ? mode : "Off";
        // Older files only specified whether a tool was part of the automatic launch.
        bool auto = key switch { "Code" => Editor, "Terminal" => Terminal, "Folder" => Explorer, _ => true };
        return auto ? "Auto" : "Manual";
    }

    internal bool ValidProjectModes()
    {
        if (ProjectModes is not { Count: > 0 }) return true;
        if (Kind != "Project" || Web == null) return false;
        var links = Links();
        foreach (var (key, mode) in ProjectModes)
        {
            if (mode is not ("Auto" or "Manual" or "Off" or "Layout") ||
                mode == "Layout" && string.IsNullOrWhiteSpace(LayoutLink)) return false;
            if (key is "Code" or "Terminal" or "Folder") continue;
            if (!key.StartsWith("Url:", StringComparison.Ordinal) || !int.TryParse(key.AsSpan(4), out int i)
                || (uint)i >= links.Length || key != $"Url:{i}") return false;
        }
        // Conflicting duplicate URLs could otherwise launch once via PowerToys and once directly.
        var seen = new HashSet<string>();
        foreach (string link in links)
            if (!Uri.TryCreate(link, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
                || url.Host.Length == 0 || !seen.Add(url.AbsoluteUri)) return false;
        return true;
    }

    internal IEnumerable<(ProjectItem Item, string Mode)> ProjectEntries()
    {
        if (LayoutLink.Length > 0) yield return (new("Layout", LayoutLink), "Auto");
        yield return (new("Code", Workspace.Length > 0 ? Workspace : Target), ProjectMode("Code"));
        yield return (new("Terminal", TerminalDir.Length > 0 ? TerminalDir : Target), ProjectMode("Terminal"));
        yield return (new("Folder", Target), ProjectMode("Folder"));
        int index = 0;
        foreach (string link in Links())
            yield return (new("Url", Uri.TryCreate(link, UriKind.Absolute, out var url) ? url.AbsoluteUri : link),
                ProjectMode($"Url:{index++}"));
    }

    internal ProjectItem[] ProjectItems() => ProjectEntries().Where(e => e.Mode == "Auto")
        .Select(e => e.Item).Distinct().ToArray();

    // Only the user's explicit "普通启动" request may replace a layout with its individual items.
    internal ProjectItem[] DirectItems() => ProjectEntries()
        .Where(e => e.Item.Kind != "Layout" && e.Mode is "Layout" or "Auto")
        .Select(e => e.Item).Distinct().ToArray();

    internal static List<Shortcut> Defaults()
    {
        // Known publish and build layouts. Don't search parent directories while loading settings.
        var app = new DirectoryInfo(AppContext.BaseDirectory);
        var dir = app.Name == "WorkStation" && app.Parent?.Name == "output" ? app.Parent.Parent
            : app.Parent?.Parent?.Name == "bin" ? app.Parent.Parent.Parent : null;
        return
        [
            new() { Name = dir == null ? "我的文档" : "WorkStation", Kind = "Project",
                Target = dir?.FullName ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Alias = dir == null ? "documents wd" : "ws 工作站 gzz" },
            new() { Name = "终端", Kind = "App", Target = "wt.exe", Alias = "wt terminal zd zhongduan" },
            new() { Name = "文件资源管理器", Kind = "App", Target = "explorer.exe", Alias = "文件管理器 explorer files wjglq" },
            new() { Name = "GitHub", Kind = "Url", Target = "https://github.com/", Alias = "gh" },
            new() { Name = "记事本", Kind = "App", Target = "notepad.exe", Alias = "notepad jsb jishiben" }
        ];
    }

    internal int Score(string query)
    {
        query = query.Trim();
        if (query.Length == 0) return 0;
        // At the same match quality prefer explicit aliases, then names, then derived initials.
        int best = Match(Name, 1);
        _aliases ??= Alias.Split([' ', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var alias in _aliases) best = Math.Max(best, Match(alias, 2));
        if (best < 400 && char.IsAsciiLetterOrDigit(query[0]))
            best = Math.Max(best, Match(_initials ??= Pinyin.Initials(Name, out _positions), 0));
        return best;

        int Match(string value, int priority)
        {
            if (query.Length > value.Length) return -1;
            if (value.Equals(query, StringComparison.OrdinalIgnoreCase)) return 400 + priority;
            int start = value.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (start == 0) return 300 + priority;
            if (start > 0) return 200 - Math.Min(start, 95) + priority;

            int next = 0;
            foreach (char c in query)
            {
                char upper = char.ToUpperInvariant(c);
                while (next < value.Length && char.ToUpperInvariant(value[next]) != upper) next++;
                if (next == value.Length) return -1;
                next++;
            }
            return 100 - Math.Min(next - query.Length, 99) + priority;
        }
    }

    // Highlight only a literal span or initials that can be mapped back to the displayed name.
    internal (int Start, int End) HighlightRange(string query)
    {
        int offset = Name.IndexOf(query,StringComparison.OrdinalIgnoreCase);
        if (offset >= 0) return (offset,offset + query.Length);
        if (query.Length == 0 || !char.IsAsciiLetterOrDigit(query[0])) return default;
        _initials ??= Pinyin.Initials(Name,out _positions);
        offset = _initials.IndexOf(query,StringComparison.OrdinalIgnoreCase);
        return offset < 0 ? default : (_positions[offset],_positions[offset + query.Length - 1] + 1);
    }
}
