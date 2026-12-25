using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace WorkStation;

internal sealed record ProjectSession(DateTimeOffset At, List<ProjectItem> Items, bool Partial = false)
{
    internal bool Valid => Items is { Count: > 0 } && Items.TrueForAll(i =>
        i is { Restorable: true } && !string.IsNullOrWhiteSpace(i.Target));

    // Only targets that still belong to the project can be replayed. A layout and
    // the individual tools it owns must never be replayed together.
    internal IEnumerable<(ProjectItem Item, string Mode)> Plan(Shortcut project)
    {
        var current = project.ProjectEntries().ToArray();
        bool hasLayout = Items.Any(i => i.Kind == "Layout" && current.Any(e => e.Item == i));
        foreach (var item in Items.Distinct())
        {
            var mode = current.FirstOrDefault(e => e.Item == item).Mode;
            if (mode == "Layout" && hasLayout) mode = "Covered";
            yield return (item,mode ?? "Removed");
        }
    }
}

internal sealed record ProjectItem(string Kind, string Target)
{
    internal string Label => Kind switch
    {
        "Code" => "VS Code", "Terminal" => "终端", "Folder" => "文件夹", "Url" => "网页",
        "Layout" => "PowerToys 布局", "App" => "程序", "File" => "文件", _ => "未知入口"
    };

    internal bool Restorable => Kind is "Code" or "Terminal" or "Folder" or "Url" or "Layout";
    internal static string ModeLabel(string mode) => mode switch
    {
        "Auto" => "随项目打开", "Manual" => "仅手动打开", "Layout" => "交给布局", _ => "停用"
    };

    // URLs only need parsing. File, process and shell probes always run on a worker.
    internal string? Check() => Prepare(false);
    internal string? Open() => Prepare(true);
    internal async Task<(bool Open, bool Starting, string? Error)> ProbeAsync()
    {
        if (Kind == "Url") return (false,false,Check());
        try
        {
            return await Task.Run(() =>
            {
                if (ProjectWindows.IsStarting(this)) return (false,true,null);
                if (ProjectWindows.IsOpen(this)) return (true,false,null);
                return (false,false,Check());
            }).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException) { return (false,false,"检查超时"); }
    }

    private string? Prepare(bool launch)
    {
        try
        {
            string path = Target.Trim().Trim('"');
            if (path.Length == 0) return "目标为空";
            if (Kind is not ("Url" or "App") && !Path.IsPathFullyQualified(path)) return "需要完整路径";
            if (launch && Restorable && ProjectWindows.TryFocus(this)) return null;
            ProcessStartInfo info;
            switch (Kind)
            {
                case "Code":
                    if (!Directory.Exists(path) && !(path.EndsWith(".code-workspace",
                        StringComparison.OrdinalIgnoreCase) && File.Exists(path))) return "工作区不可用";
                    if (FindCode() is not { } code) return "未找到 VS Code";
                    info = new(code) { ArgumentList = { path } };
                    break;
                case "Terminal":
                    if (!Directory.Exists(path)) return "起始目录不可用";
                    // Keep user paths (especially ';') out of Terminal's command syntax.
                    if (FindTerminal() is not { } terminal) return "未找到 Windows Terminal";
                    info = new(terminal) { WorkingDirectory = path, ArgumentList = { "-d", "." } };
                    break;
                case "Folder":
                    if (!Directory.Exists(path)) return "目录不可用";
                    info = new(path) { UseShellExecute = true };
                    break;
                case "Url":
                    if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
                        uri.Scheme is not ("http" or "https")) return "网址无效";
                    info = new(uri.AbsoluteUri) { UseShellExecute = true };
                    break;
                case "Layout":
                    if (PowerToysLayout(path) is not { } launcher) return "请检查 PowerToys 布局快捷方式";
                    info = launcher;
                    break;
                case "App":
                    if (path.Contains('"') || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        return "请选择 .exe 程序";
                    info = new(path);
                    break;
                case "File":
                    if (!ActionStep.IsDocument(path) || !File.Exists(path)) return "文档不可用";
                    info = new(path) { UseShellExecute = true };
                    break;
                default: return "不支持该入口";
            }
            if (!launch) return null;
            if (Kind is "Code" or "Terminal") ProjectWindows.Start(this, info);
            else if (Kind == "Layout")
            {
                // A quick launcher failure is actionable. A slow handoff is not evidence
                // of failure and must never trigger a second launch automatically.
                using var child = Process.Start(info);
                if (child == null || child.WaitForExit(400) && child.ExitCode != 0)
                    return "布局启动器未能完成启动，可选择普通启动";
            }
            else Process.Start(info)?.Dispose();
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException or ArgumentException or NotSupportedException or COMException
            or MissingMemberException or TargetInvocationException or InvalidComObjectException)
        { return launch ? "启动失败，请检查路径、权限或程序安装" : "路径或程序不可用"; }
    }

    private static IEnumerable<string> SearchPath() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
        .Select(dir => dir.Trim().Trim('"')).Where(dir => Path.IsPathFullyQualified(dir));

    private static string? FindTerminal()
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        return File.Exists(alias) ? alias : SearchPath().Select(dir => Path.Combine(dir, "wt.exe")).FirstOrDefault(File.Exists);
    }

    private static string? FindCode()
    {
        foreach (string bin in SearchPath())
        {
            var exe = Path.Combine(bin, "Code.exe");
            if (File.Exists(exe)) return exe;
            if (!File.Exists(Path.Combine(bin, "code.cmd"))) continue;
            exe = Path.GetFullPath(Path.Combine(bin, "..", "Code.exe"));
            if (File.Exists(exe)) return exe;
        }
        foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") })
        {
            var exe = Path.Combine(dir, "Microsoft VS Code", "Code.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    private static ProcessStartInfo? PowerToysLayout(string path)
    {
        // Read the link, never ask ShellExecute to run an arbitrary .lnk during restoration.
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path) ||
            Type.GetTypeFromProgID("WScript.Shell") is not { } type) return null;
        object? shell = Activator.CreateInstance(type);
        if (shell == null) return null;
        object? link = null;
        try
        {
            link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [path]);
            if (link == null) return null;
            string? Read(string property) => link.GetType().InvokeMember(property, BindingFlags.GetProperty,
                null,link,null) as string;
            string? exe = Read("TargetPath"), arguments = Read("Arguments");
            const string launcher = "PowerToys.WorkspacesLauncher.exe";
            if (string.IsNullOrWhiteSpace(exe) || string.IsNullOrWhiteSpace(arguments) ||
                !Path.IsPathFullyQualified(exe) || !Path.GetFileName(exe).Equals(launcher, StringComparison.OrdinalIgnoreCase))
                return null;
            var roots = new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles };
            if (!roots.Any(root => Path.GetFullPath(exe).StartsWith(
                Path.Combine(Environment.GetFolderPath(root), "PowerToys") + "\\", StringComparison.OrdinalIgnoreCase)) || !File.Exists(exe))
                return null;
            string[] args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (args.Length is < 1 or > 2 || !Guid.TryParse(args[0].Trim('"'), out _) ||
                args.Length == 2 && !int.TryParse(args[1], out _)) return null;
            var start = new ProcessStartInfo(exe);
            foreach (var arg in args) start.ArgumentList.Add(arg.Trim('"'));
            return start;
        }
        finally
        {
            if (link != null) Marshal.ReleaseComObject(link);
            Marshal.ReleaseComObject(shell);
        }
    }
}

public partial class MainWindow
{
    // The list belongs to this launch (and, for an action, its retry), never to a later restore.
    private async Task<string?> OpenProject(Shortcut project, List<ProjectItem> opened, CancellationToken token,
        bool markUsed = false, bool withoutLayout = false, bool recordSession = true)
    {
        var items = withoutLayout ? project.DirectItems() : project.ProjectItems();
        if (items.Length == 0) return "没有随项目启动的入口，可单独打开或编辑项目。";
        var errors = new List<string>();
        int before = opened.Count;
        foreach (var item in items)
        {
            if (token.IsCancellationRequested || _closing) break;
            if (opened.Contains(item)) continue;
            if (await Task.Run(item.Open) is string error) errors.Add($"{item.Label} · {error}");
            else opened.Add(item);
        }
        if (recordSession && !_closing && opened.Count > before &&
            _settings.Entries.FirstOrDefault(e => e.Kind == "Project" && e.Id == project.Id) is { } current)
        {
            current.RememberSession(opened,items.Any(i => !opened.Contains(i)));
            if (markUsed && errors.Count == 0 && !token.IsCancellationRequested) MarkUsed(current);
            else Persist();
        }
        token.ThrowIfCancellationRequested();
        return errors.Count == 0 ? null : errors[0] + (errors.Count > 1 ? $"（共 {errors.Count} 项失败）" : "");
    }
}
