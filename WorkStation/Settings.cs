using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkStation;

// Fractions of the available travel on the chosen monitor, excluding the HUD itself.
internal readonly record struct HudPlacement(double X, double Y);

// Relative to the entire work area, so changing the window size doesn't move its origin.
internal readonly record struct WorkbenchAnchor(string MonitorId, double X, double Y);

// The board maps extra rows by stable id, independent of the overlay order.
internal sealed record HudCard(string Kind, bool Enabled = true, string Group = "", string Format = "", bool Extra = false)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NetworkId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NetworkName { get; init; }
    internal string Adapter(Settings s) => NetworkId ?? s.AdapterId;
    internal string AdapterLabel(Settings s) => Adapter(s) == "" ? "自动" : NetworkName ?? s.AdapterName;
    internal int Index => Kind switch
    {
        "Memory" => 2, "Network" => 3, "Proxy" => 4, "Balance" => 5, "Codex" => 6, "Cpu" => 7, _ => -1
    };
    internal string Title => Kind switch
    {
        "Memory" => "内存", "Network" => "网速", "Proxy" => "Clash Party",
        "Balance" => "API 余额", "Codex" => Group.Length == 0 ? "Codex 周额度" : "订阅额度", "Cpu" => "CPU", _ => "未知卡片"
    };
    [JsonExtensionData] public Dictionary<string,JsonElement>? Other { get; set; }
}

internal sealed partial class Settings
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkStation");
    private static readonly string FileName = Path.Combine(Folder, "settings.json");
    private static readonly string PositionFile = Path.Combine(Folder, "workbench-position.json");
    internal const int CurrentVersion = 2;
    private const int DefaultHudOpacity = 62;
    internal static string Backup => FileName + ".bak";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    internal static readonly HudCard[] BuiltIns = [new("Memory"), new("Network"), new("Proxy"),
        new("Balance",false), new("Codex",false), new("Cpu",false)];

    public int SchemaVersion { get; set; } = CurrentVersion;
    public List<Shortcut> Entries { get; set; } = Shortcut.Defaults();
    public HashSet<string> HiddenOnBoard { get; set; } = [];
    public bool ShowHud { get; set; } = true;
    public bool? PreloadSearch { get; set; } // null follows the HUD on background startup.
    public int[][]? Layout { get; set; }
    public bool Horizontal { get; set; }
    public List<HudCard> Cards { get; set; } = [.. BuiltIns];
    public string MonitorId { get; set; } = "";
    public string AdapterId { get; set; } = "";
    public string AdapterName { get; set; } = "";
    public int MagpiePort { get; set; } = 3425;
    public bool ShowIcons { get; set; } = true;
    public bool ShowLabels { get; set; } = true;
    public bool AvoidCaption { get; set; } = true;
    public int HudFont { get; set; } = 13;
    public int HudWidth { get; set; } = 274;
    public int HudOpacity { get; set; } = DefaultHudOpacity;
    public HudPlacement? HudPosition { get; set; }
    public string Corner { get; set; } = "TopRight";
    public int MarginSize { get; set; } = 16;
    public string LauncherKey { get; set; } = "Ctrl+Alt+Space";
    public string HudKey { get; set; } = "Ctrl+Alt+M";
    public string HudMoveKey { get; set; } = "Ctrl+Alt+Shift+M";
    [JsonExtensionData] public Dictionary<string,JsonElement>? Other { get; set; }
    internal bool ReadOnly => SchemaVersion > CurrentVersion;
    private bool _recovered;

    internal static Settings Parse(string json)
    {
        var s = JsonSerializer.Deserialize<Settings>(json) ?? throw new JsonException();
        if (s.HiddenOnBoard is null || s.Entries is null || s.Entries.Exists(e => e?.Name is null || e.Kind is null ||
            e.Target is null || e.Web is null || e.Alias is null)) throw new JsonException();
        var ids = new HashSet<string>();
        foreach (var entry in s.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Id) || !ids.Add(entry.Id) || entry.Steps == null ||
                !entry.ValidProjectModes() ||
                entry.Steps.Exists(step => step?.Kind == null || step.Target == null || step.WorkingDir == null))
                throw new JsonException();
            entry.Hotkey ??= "";
            entry.LayoutLink ??= "";
            entry.Workspace ??= "";
            entry.TerminalDir ??= "";
            if (entry.LastComplete is not { Valid:true, Partial:false }) entry.LastComplete = null;
            if (entry.LastSession is not { Valid:true }) entry.LastSession = entry.LastComplete;
            if (entry.LastSession is not { Partial:true }) entry.LastComplete = null;
        }
        // 0.1 / 0.2 used one boolean per overlay row.
        if (s.Other is { } old)
        {
            for (int i = 0; i < s.Cards?.Count; i++)
            {
                var card = s.Cards[i] ?? throw new JsonException();
                var key = card.Kind == "Proxy" ? "ShowProxy" : card.Kind;
                if (card.Index >= 0 && old.Remove(key, out var value) &&
                    value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    card = card with { Enabled = value.GetBoolean() };
                if (card.Kind == "Proxy" && old.Remove("ProxyGroup",out var name) && name.ValueKind == JsonValueKind.String)
                    card = card with { Group = name.GetString()! };
                s.Cards[i] = card;
            }
        }
        ids.Clear();
        if (s.Cards == null || s.Cards.Exists(c => c?.Kind == null || c.Group == null || c.Format == null ||
            c.NetworkId is { Length: > 0 } id && !Guid.TryParse(id,out _) ||
            string.IsNullOrWhiteSpace(c.Id) || !ids.Add(c.Id)) || s.MagpiePort is < 1 or > 65535 ||
            string.IsNullOrEmpty(s.LauncherKey) || string.IsNullOrEmpty(s.HudKey) || string.IsNullOrEmpty(s.HudMoveKey))
            throw new JsonException();
        if (s.Corner is not ("TopLeft" or "TopRight" or "BottomLeft" or "BottomRight")) s.Corner = "TopRight";
        for (int i = 0; i < s.Cards.Count; i++)
            if (s.Cards[i] is { Kind:"Network", Extra:false } network)
                s.Cards[i] = network with { NetworkId = null, NetworkName = null };
        foreach (var card in BuiltIns)
        {
            int count = s.Cards.Count(c => c.Kind == card.Kind && !c.Extra);
            if (count == 0) s.Cards.Add(card with { Enabled = false, Id = Guid.NewGuid().ToString("N") });
            else if (count > 1) throw new JsonException();
        }
        if (s.Layout != null && !LayoutBoard.IsValidLayout(s.Layout,s.Cards.Count(c=>c.Extra))) throw new JsonException();
        if (!s.ReadOnly) s.SchemaVersion = CurrentVersion;
        s.MonitorId ??= "";
        s.AdapterId ??= "";
        s.AdapterName ??= "";
        s.HudOpacity = Math.Clamp(s.HudOpacity, 15, 100);
        if (s.HudPosition is { } p)
            s.HudPosition = new(Math.Clamp(p.X, 0, 1), Math.Clamp(p.Y, 0, 1));
        s.HudWidth = Math.Clamp(s.HudWidth, 240, 400);
        s.HudFont = Math.Clamp(s.HudFont, 11, 18);
        s.MarginSize = Math.Clamp(s.MarginSize, 0, 80);
        return s;
    }

    // Window position belongs to this PC. Dragging should not rotate the settings backup.
    internal static WorkbenchAnchor? LoadPosition()
    {
        try
        {
            if (!File.Exists(PositionFile)) return null;
            var anchor = JsonSerializer.Deserialize<WorkbenchAnchor>(File.ReadAllText(PositionFile));
            return !string.IsNullOrEmpty(anchor.MonitorId) && anchor.X is >= 0 and <= 1 &&
                anchor.Y is >= 0 and <= 1 ? anchor : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static bool SavePosition(WorkbenchAnchor? anchor)
    {
        try
        {
            if (anchor == null)
            {
                File.Delete(PositionFile);
                return true;
            }
            Directory.CreateDirectory(Folder);
            File.WriteAllText(PositionFile, JsonSerializer.Serialize(anchor.Value));
            return true;
        }
        catch (DirectoryNotFoundException) when (anchor == null) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static Settings Load(out string? warning)
    {
        warning = null;
        if (!File.Exists(FileName)) return new();
        foreach (string path in new[] { FileName, FileName + ".bak" })
        {
            try
            {
                string json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("SchemaVersion", out var v) && v.ValueKind == JsonValueKind.Number &&
                    v.TryGetInt32(out int version) && version > CurrentVersion)
                {
                    warning = "配置来自更高版本，当前只读，修改不会写回。";
                    try { return Parse(json); }
                    catch (JsonException) { return new() { SchemaVersion = version }; }
                }
                var s = Parse(json);
                // Only upgrade the previous default. Preserve custom opacity and explicit imports.
                if (s.HudOpacity == 82 && !doc.RootElement.TryGetProperty(nameof(HudMoveKey), out _))
                    s.HudOpacity = DefaultHudOpacity;
                if (path != FileName)
                {
                    warning = "已加载上一版备份。下次保存将保留损坏的原文件。";
                    s._recovered = true;
                }
                return s;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        warning = "配置与备份均不可用，暂用默认值。下次保存将保留原文件。";
        return new() { _recovered = true };
    }

    internal bool Save(Settings? replacing = null)
    {
        if (ReadOnly) return false;
        try
        {
            Directory.CreateDirectory(Folder);
            string temp = FileName + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            using var check = JsonDocument.Parse(File.ReadAllBytes(temp));
            if (check.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (File.Exists(FileName))
                File.Replace(temp, FileName, FileName + ((_recovered || replacing?._recovered == true) ? ".damaged" : ".bak"));
            else File.Move(temp, FileName);
            _recovered = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    internal Settings Copy()
    {
        var copy = (Settings)MemberwiseClone();
        copy.Cards = [.. Cards];
        copy.HiddenOnBoard = [.. HiddenOnBoard];
        return copy;
    }
}
