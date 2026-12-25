using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace WorkStation;

internal sealed record ActionStep
{
    public string Kind { get; set; } = "";
    public string Target { get; set; } = "";
    public string WorkingDir { get; set; } = "";
    public int Seconds { get; set; } = 10;
    public bool WaitForExit { get; set; }
    public bool Optional { get; set; }
    public bool NeedsReview { get; set; }
    internal bool ReviewPending => Kind == "Script" && NeedsReview;

    internal static bool IsDocument(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".txt" or ".md" or ".log" or ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".csv" or ".json" or
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".mp4" or ".mov" or ".mp3" or ".wav";
    internal Shortcut? Project(IReadOnlyList<Shortcut> entries) =>
        entries.FirstOrDefault(e => e.Kind == "Project" && e.Id == Target);
    private string DirectoryForScript => WorkingDir.Length > 0 ? WorkingDir : Path.GetDirectoryName(Target) ?? "";

    internal string Describe(IReadOnlyList<Shortcut> entries) => Kind switch
    {
        "Project" => $"打开项目   {Project(entries)?.Name ?? "请选择项目"}",
        "App" => $"打开程序   {Target}", "Url" => $"打开网页   {Target}",
        "Folder" => $"打开目录   {Target}", "File" => $"打开文档   {Target}",
        "Delay" => $"等待 {Seconds} 秒", "Notify" => $"通知   {Target}",
        "HudOn" => "显示参数台", "HudOff" => "隐藏参数台",
        "WaitWindow" => $"等待窗口   {Target}  ·  {Seconds} 秒内",
        "WaitService" => $"等待本机服务   {Target}  ·  {Seconds} 秒内",
        "Script" => $"运行脚本   {Target}  ·  " + (WaitForExit ? $"等待退出，最多 {Seconds} 秒" : "启动后继续"),
        _ => "不支持的步骤"
    };

    internal string ScriptDetails => $"工作目录  {DirectoryForScript}";

    internal string? Check(IReadOnlyList<Shortcut> entries)
    {
        if ((Kind is "Delay" or "WaitWindow" or "WaitService" || Kind == "Script" && WaitForExit) &&
            Seconds is < 1 or > 86400) return "时间须为 1 至 86400 秒的整数。";
        if (Kind is "HudOn" or "HudOff" or "Delay") return null;
        if (string.IsNullOrWhiteSpace(Target) || Target.Contains('\0')) return "请填写步骤目标。";
        switch (Kind)
        {
            case "Project": return Project(entries) != null ? null : "项目不存在，请重新选择。";
            case "App": return Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !Target.Contains('"')
                && (Path.GetFileName(Target) == Target || Path.IsPathFullyQualified(Target)) ? null : "请填写 .exe 名称或完整路径。";
            case "Folder": return Path.IsPathFullyQualified(Target) ? null : "请填写完整的目录路径。";
            case "File": return Path.IsPathFullyQualified(Target) && IsDocument(Target) ? null : "请选择文档、图片或媒体文件的完整路径。";
            case "Url": return Uri.TryCreate(Target, UriKind.Absolute, out var url) &&
                url.Scheme is "http" or "https" && url.Host.Length > 0 ? null : "请填写 HTTP 或 HTTPS 网址。";
            case "Script":
                static bool Local(string path) => Path.IsPathFullyQualified(path) && Path.GetPathRoot(path)?.Length == 3
                    && !path.Contains('"') && !path.Contains('\0');
                if (!Local(Target) || !Target.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
                    return "请选择本机 .ps1 脚本。";
                return WorkingDir.Length == 0 || Local(WorkingDir) ? null : "请填写本机工作目录的完整路径。";
            case "WaitWindow": return Target.IndexOfAny(Path.GetInvalidFileNameChars()) == -1 &&
                !Target.Equals(".exe", StringComparison.OrdinalIgnoreCase) ? null : "请填写进程名，如 Code.exe。";
            case "WaitService": return Uri.TryCreate(Target, UriKind.Absolute, out var service) &&
                service.Scheme == "http" && service.Host is "127.0.0.1" or "localhost" && service.UserInfo.Length == 0
                && service.Port > 0 ? null : "请填写 http://localhost 或 http://127.0.0.1 的服务地址。";
            case "Notify": return Target.Length <= 240 ? null : "通知最多 240 个字符。";
            default: return "不支持此操作类型。";
        }
    }

    // Invoked on a worker after the user's explicit approval of script steps.
    internal async Task<string?> RunBackground(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ReviewPending) return "导入的脚本尚未启用";
        if (Kind == "Delay")
        {
            await Task.Delay(TimeSpan.FromSeconds(Seconds), token);
            return null;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (Kind is "WaitWindow" or "WaitService" || Kind == "Script" && WaitForExit)
            limit.CancelAfter(TimeSpan.FromSeconds(Seconds));
        try
        {
            switch (Kind)
            {
                case "Script":
                    if (!File.Exists(Target) || !Directory.Exists(DirectoryForScript)) return "找不到脚本或工作目录";
                    string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    token.ThrowIfCancellationRequested();
                    using (var child = Process.Start(new ProcessStartInfo(shell)
                    {
                        WorkingDirectory = DirectoryForScript, CreateNoWindow = true, UseShellExecute = false,
                        ArgumentList = { "-NoProfile", "-NonInteractive", "-File", Target }
                    }))
                    {
                        if (child == null) return "脚本未能启动";
                        if (!WaitForExit) return null;
                        await child.WaitForExitAsync(limit.Token);
                        return child.ExitCode == 0 ? null : $"脚本退出码 {child.ExitCode}";
                    }
                case "WaitWindow":
                    string processName = Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Target[..^4] : Target;
                    while (true)
                    {
                        limit.Token.ThrowIfCancellationRequested();
                        bool ready = false;
                        foreach (var process in Process.GetProcessesByName(processName))
                        {
                            using (process)
                            {
                                try { ready |= process.MainWindowHandle != IntPtr.Zero; }
                                catch (InvalidOperationException) { }
                            }
                        }
                        if (ready) return null;
                        await Task.Delay(500, limit.Token);
                    }
                case "WaitService":
                    using (var http = new HttpClient(new HttpClientHandler
                        { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }))
                    {
                        http.Timeout = Timeout.InfiniteTimeSpan;
                        while (true)
                        {
                            try
                            {
                                using var request = new HttpRequestMessage(HttpMethod.Get, Target);
                                using var result = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                                if ((int)result.StatusCode is >= 200 and < 400) return null;
                            }
                            catch (HttpRequestException) { }
                            await Task.Delay(600, limit.Token);
                        }
                    }
                default: return new ProjectItem(Kind, Target).Open();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return Kind == "Script" ? "等待超时，脚本可能仍在运行" : "等待超时，目标尚未就绪"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        { return "无法执行，请检查目标、权限或程序安装"; }
    }
}
