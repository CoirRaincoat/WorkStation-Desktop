using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace WorkStation;

internal sealed partial class Settings
{
    // Only presentation settings travel in a layout. Keep machine bindings, hotkeys and commands local.
    private static readonly string[] LayoutFields = [nameof(Layout), nameof(Cards), nameof(ShowHud), nameof(Horizontal),
        nameof(ShowIcons), nameof(ShowLabels), nameof(HudFont), nameof(HudWidth), nameof(HudOpacity),
        nameof(Corner), nameof(HudPosition), nameof(MarginSize), nameof(AvoidCaption), nameof(HiddenOnBoard)];

    internal string Export(bool layout)
    {
        var data = JsonSerializer.SerializeToNode(this)!.AsObject();
        if (layout)
        {
            var subset = new JsonObject { [nameof(SchemaVersion)] = SchemaVersion };
            foreach (string field in LayoutFields) subset[field] = data[field]?.DeepClone();
            foreach (var card in subset[nameof(Cards)]!.AsArray())
            {
                card!.AsObject().Remove(nameof(HudCard.NetworkId));
                card.AsObject().Remove(nameof(HudCard.NetworkName));
            }
            data = subset;
        }
        data["ExportType"] = layout ? "WorkStation.Layout" : "WorkStation.Settings";
        return data.ToJsonString(Json);
    }

    internal Settings Import(string json, out bool layout)
    {
        if (JsonNode.Parse(json) is not JsonObject data || data[nameof(SchemaVersion)] == null)
            throw new JsonException();
        string? type = data["ExportType"]?.GetValue<string>();
        data.Remove("ExportType");
        layout = type == "WorkStation.Layout";
        if (layout)
        {
            if (data[nameof(Cards)] is not JsonArray || !data.ContainsKey(nameof(Layout))) throw new JsonException();
            var local = JsonSerializer.SerializeToNode(this)!.AsObject();
            local[nameof(SchemaVersion)] = data[nameof(SchemaVersion)]!.DeepClone();
            foreach (string field in LayoutFields)
                if (data.ContainsKey(field)) local[field] = data[field]?.DeepClone();
            // Older corner-only layouts should also clear an existing free position.
            if (data.ContainsKey(nameof(Corner)) && !data.ContainsKey(nameof(HudPosition)))
                local[nameof(HudPosition)] = null;
            data = local;
        }
        else if (type is not (null or "WorkStation.Settings") || data[nameof(Entries)] is not JsonArray)
            throw new JsonException();

        var candidate = Parse(data.ToJsonString());
        if (layout)
        {
            for (int i = 0; i < candidate.Cards.Count; i++)
            {
                var card = candidate.Cards[i];
                if (card.Kind != "Network") continue;
                var original = Cards.FirstOrDefault(c => c.Kind == "Network" && (c.Id == card.Id || !c.Extra && !card.Extra));
                candidate.Cards[i] = card with { NetworkId = original?.NetworkId, NetworkName = original?.NetworkName };
            }
        }
        else
            foreach (var step in candidate.Entries.SelectMany(e => e.Steps))
                if (step.Kind == "Script") step.NeedsReview = true;
        return candidate;
    }

    internal static bool ProtectedFile(string path) => new[] { FileName, Backup, FileName + ".tmp", FileName + ".damaged", PositionFile }
        .Contains(Path.GetFullPath(path), StringComparer.OrdinalIgnoreCase);

    // No shell activation, opening shortcuts, requesting URLs or probing network shares during preview.
    internal List<string> ImportNotes(bool layout)
    {
        var notes = new List<string>();
        foreach (var card in Cards.Where(c => c.Index < 0))
            notes.Add($"未知卡片「{card.Kind}」将保留为占位符。");
        var existing = Entries.Select(e => e.Id).ToHashSet();
        int missing = HiddenOnBoard.RemoveWhere(id => !existing.Contains(id));
        if (missing != 0) notes.Add($"{missing} 条入口显隐设置没有对应的本机入口，已跳过。");
        if (layout) return notes;

        var drives = DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable)
            .Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        void Inspect(string label, string kind, string target)
        {
            if (kind == "Url")
            {
                if (!Uri.TryCreate(target, UriKind.Absolute,out var link) || link.Scheme is not ("https" or "http") || link.Host == "")
                    notes.Add($"{label} · 网址无效");
                return;
            }
            if (kind == "App" && Path.GetFileName(target) == target && target.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))
            {
                if (!new[] { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) }
                    .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(p => p.Trim().Trim('"')))
                    .Any(p => drives.Contains(Path.GetPathRoot(p) ?? "") && File.Exists(Path.Combine(p,target))))
                    notes.Add($"{label} · 未找到程序 {target}");
                return;
            }
            if (!drives.Contains(Path.GetPathRoot(target) ?? ""))
                notes.Add($"{label} · 非本机路径或驱动器不可用，未检查 {target}");
            else if (!(kind is "Terminal" or "Folder" ? Directory.Exists(target) :
                         kind == "Code" && Directory.Exists(target) || File.Exists(target)))
                notes.Add($"{label} · 未找到 {target}");
        }
        foreach (var entry in Entries)
        {
            if (entry.Kind == "Project")
            {
                foreach (var (item,mode) in entry.ProjectEntries())
                    if (mode != "Off") Inspect(entry.Name + " / " + item.Label,item.Kind,item.Target);
            }
            else if (entry.Kind == "Action")
            {
                for (int i = 0; i < entry.Steps.Count; i++)
                {
                    var step = entry.Steps[i];
                    string label = $"{entry.Name} / 第 {i+1} 步";
                    if (step.Check(Entries) is { } issue) notes.Add($"{label} · {issue}");
                    else if (step.Kind is "App" or "Folder" or "File" or "Script") Inspect(label,step.Kind,step.Target);
                    if (step.ReviewPending && step.WorkingDir.Length != 0) Inspect(label,"Folder",step.WorkingDir);
                }
            }
            else if (entry.Kind is "App" or "Folder" or "File" or "Url") Inspect(entry.Name,entry.Kind,entry.Target);
            else notes.Add($"{entry.Name} · 未知入口类型 {entry.Kind}");
        }
        return notes;
    }
}

public partial class MainWindow
{
    private void FileOptions(object sender, RoutedEventArgs e)
    {
        if (_dialog || InSettings || Board.Editing || _launching) return;
        var menu = Options((Button)sender);
        Option(menu,"导出布局…",false,() => TransferFile("layout"));
        Option(menu,"导出完整备份…",false,() => TransferFile("full"));
        menu.Items.Add(new Separator { Style = (Style)FindResource("ChoiceDivider") });
        Option(menu,"导入并预览…",false,() => TransferFile("import"));
        Option(menu,"恢复上一版配置…",false,() => TransferFile("restore"));
        menu.IsOpen = true;
    }

    private async void TransferFile(string command)
    {
        if (_dialog || InSettings || Board.Editing || _launching) return;
        if (_settings.ReadOnly) { Warn("当前配置来自更高版本，请用对应版本管理配置。"); return; }
        _dialog = true;
        try
        {
            bool restore = command == "restore";
            if (command is "layout" or "full")
            {
                bool layout = command == "layout";
                var save = new SaveFileDialog { Filter = "WorkStation (*.json)|*.json", DefaultExt = ".json",
                    Title = layout ? "导出布局（包含卡片来源名称）" : "完整备份含路径、网址、操作和恢复记录，请妥善保管",
                    FileName = layout ? "WorkStation.layout.json" : "WorkStation.settings.json" };
                if (save.ShowDialog(this) != true) return;
                if (Settings.ProtectedFile(save.FileName)) { Warn("请另选文件，避免覆盖正在使用的配置与备份。"); return; }
                await File.WriteAllTextAsync(save.FileName,_settings.Export(layout));
                Warn(layout ? "已导出工作台与参数台布局。" : "已导出完整备份，请妥善保管。");
                return;
            }
            string path = Settings.Backup;
            if (!restore)
            {
                var open = new OpenFileDialog { Filter = "WorkStation 配置|*.json;*.bak", Title = "选择配置或布局进行预览" };
                if (open.ShowDialog(this) != true) return;
                path = open.FileName;
            }
            if (restore && !File.Exists(path)) { Warn("尚无上一版配置。"); return; }
            IsEnabled = false;
            var (candidate,onlyLayout,notes) = await Task.Run(() =>
            {
                var s = _settings.Import(File.ReadAllText(path),out bool layout);
                return (s,layout,s.ReadOnly ? new List<string>() : s.ImportNotes(layout));
            });
            IsEnabled = true;
            if (_closing) return;
            if (candidate.ReadOnly) { Warn("文件来自更高版本，不能覆盖当前配置。"); return; }
            if (!ReviewImport(candidate,onlyLayout,notes,restore)) return;
            if (!onlyLayout && !SetKeys(candidate.LauncherKey,candidate.HudKey,candidate.HudMoveKey,false,out var issue,source:candidate.Entries))
            { Warn(issue); return; }
            if (!candidate.Save(_settings))
            {
                if (!onlyLayout) SetKeys(_settings.LauncherKey,_settings.HudKey,_settings.HudMoveKey,true,out _);
                Warn("保存失败，原配置已保留。");
                return;
            }
            _settings = candidate;
            SyncExtraCards(candidate);
            Board.Apply(candidate.Layout);
            BuildEntries();
            Warn(onlyLayout ? "布局已应用，保留了本机入口和热键。" : "配置已应用。如需撤销，请在下次保存前恢复上一版。");
            ApplyPanel(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or ArgumentException or FormatException or NotSupportedException)
        { Warn("未能处理文件，请检查读写权限、格式、卡片位置和配置版本。"); }
        finally { IsEnabled = true; _dialog = false; Keyboard.Focus(Query); }
    }

    private bool ReviewImport(Settings s,bool layout,List<string> notes,bool restore)
    {
        var dialog = new ReviewWindow(this,restore ? "恢复上一版配置" : layout ? "预览布局" : "预览完整配置",
            layout ? "替换工作台布局和参数台位置、样式、卡片与开关。保留本机入口、热键、显示器、网卡和端口。" :
            "应用后将替换当前配置，包括入口、热键和恢复记录。请核对文件来源。预览和导入不会执行操作。");
        void Line(string text, bool warning = false) => dialog.Row(new TextBlock { Text = text,
            TextWrapping = TextWrapping.Wrap, Foreground = warning ? Brushes.LightSalmon : dialog.Foreground });
        string hud = s.ShowHud ? $"显示 {s.Cards.Count(c => c.Enabled)} 张卡片" : "关闭";
        Line($"参数台   ·   {hud}   ·   {(s.Horizontal ? "横排" : "纵排")}   ·   字号 {s.HudFont}\n" +
            string.Join("、",s.Cards.Select(CardName)));
        if (s.HiddenOnBoard.Count != 0) Line("工作台隐藏   ·   " +
            string.Join("、",s.Entries.Where(item => s.HiddenOnBoard.Contains(item.Id)).Select(item => item.Name)));
        var apply = dialog.Command("应用",true);
        string? conflict = null;
        if (!layout)
        {
            Line($"共 {s.Entries.Count} 个入口   ·   Magpie 本机端口 {s.MagpiePort}\n" +
                $"工作台 {s.LauncherKey}   ·   参数台 {s.HudKey}   ·   移动参数台 {s.HudMoveKey}");
            SetKeys(s.LauncherKey,s.HudKey,s.HudMoveKey,false,out conflict,source:s.Entries,preview:true);
            if (conflict != null)
            {
                Line(conflict,true);
                var keep = new CheckBox { Content = "沿用本机的工作台、参数台开关和移动热键，清空导入的操作热键" };
                dialog.Row(keep);
                apply.IsEnabled = false;
                keep.Checked += (_,_) => apply.IsEnabled = true;
                keep.Unchecked += (_,_) => apply.IsEnabled = false;
            }
        }
        foreach (string note in notes) Line(note,true);
        int scripts = 0;
        if (!layout)
        {
            foreach (var entry in s.Entries)
            {
                string description = entry.Kind switch
                {
                    "Project" => string.Join("\n",entry.ProjectEntries().Select(e =>
                        $"{e.Item.Label} · {ProjectItem.ModeLabel(e.Mode)} · {e.Item.Target}")),
                    "Action" => string.Join("\n",entry.Steps.Select(step => step.Describe(s.Entries))),
                    _ => entry.Target
                };
                scripts += entry.Steps.Count(step => step.ReviewPending);
                Line(entry.Name + (entry.Hotkey.Length > 0 ? "   ·   " + entry.Hotkey : "") + "\n" + description);
            }
        }
        dialog.Hint.Text = scripts > 0 ? $"{scripts} 个脚本将停用。请在操作编辑页逐项审核后启用，相关热键暂不注册。"
            : notes.Count > 0 ? "有待检查的入口或卡片。可以取消，也可导入后修正。" : "确认后才会写入配置。";
        dialog.Command("取消").Click += (_,_) => dialog.Close();
        apply.Click += (_,_) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return false;
        if (conflict != null)
        {
            s.LauncherKey = _settings.LauncherKey;
            s.HudKey = _settings.HudKey;
            s.HudMoveKey = _settings.HudMoveKey;
            foreach (var entry in s.Entries) entry.Hotkey = "";
        }
        return true;
    }
}
