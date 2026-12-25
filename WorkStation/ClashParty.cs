using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WorkStation;

// One read-only subscription. Only the last presentation and group names reach the UI.
internal sealed class ClashParty : IDisposable
{
    internal sealed record Reading(string Label, string Value, string Detail, string[] Groups, bool Warning = false,
        int? Delay = null, bool OldDelay = false)
    {
        internal string DelayText => Delay is int ms ? $"{ms} ms" + (OldDelay ? " (旧)" : "") : "— ms";
    }
    private static readonly Reading Pending = new("代理", "连接中…", "", []);
    private Dictionary<string, Reading> _values = new();
    private DateTimeOffset? _lastGood;
    internal string[] Groups { get; private set; } = [];
    internal Reading For(string group) => _values.GetValueOrDefault(group, Pending);
    internal event Action? Changed;
    private CancellationTokenSource? _watch;
    private string[] _groups = [];

    internal void Watch(IEnumerable<string> groups)
    {
        string[] required = groups.Distinct().Order(StringComparer.Ordinal).ToArray();
        if (required.SequenceEqual(_groups)) return;
        _groups = required;
        // Keep one controller even if the two surfaces request different selectors.
        if (required.Length > 0 && _watch != null) return;
        _watch?.Cancel();
        _watch = null;
        _values.Clear();
        _lastGood = null;
        if (required.Length == 0) return;
        _watch = new();
        _ = RefreshAsync(_watch);
    }

    private async Task RefreshAsync(CancellationTokenSource source)
    {
        var token = source.Token;
        int failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var connection = new Controller();
                while (!token.IsCancellationRequested)
                {
                    var requested = _groups;
                    Dictionary<string,Reading> results;
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(4));
                        results = await Task.Run(() => connection.ReadAsync(requested, timeout.Token), token);
                        if (token.IsCancellationRequested) return;
                        _lastGood = DateTimeOffset.Now;
                        failures = 0;
                    }
                    catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException
                        or UnauthorizedAccessException or InvalidOperationException or JsonException or TimeoutException
                        or System.ComponentModel.Win32Exception)
                    {
                        if (token.IsCancellationRequested) return;
                        failures++;
                        var label = e.GetBaseException() switch
                        {
                            UnauthorizedAccessException => "无权读取",
                            JsonException => "格式异常",
                            OperationCanceledException or TimeoutException => "读取超时",
                            _ => "未连接"
                        };
                        results = new();
                        foreach (var group in requested)
                        {
                            var old = For(group);
                            results[group] = _lastGood is { } at && old != Pending
                                ? old with { Label = $"过期 {at:HH:mm}", Warning = true, Detail = $"{label} · 正在重连" }
                                : new("代理", label, "Clash Party 本机管道 · 自动重连", Groups, true);
                        }
                    }
                    if (token.IsCancellationRequested) return;
                    var choices = results.Values.First().Groups;
                    if (_values.Count != results.Count || !Groups.SequenceEqual(choices) || results.Any(pair =>
                    {
                        var old = For(pair.Key);
                        var next = pair.Value;
                        return old.Label != next.Label || old.Value != next.Value ||
                            old.Detail != next.Detail || old.Warning != next.Warning || old.Delay != next.Delay ||
                            old.OldDelay != next.OldDelay;
                    }))
                    {
                        Groups = choices;
                        _values = results;
                        Changed?.Invoke();
                    }
                    if (requested != _groups) continue;
                    await Task.Delay(TimeSpan.FromSeconds(5 << Math.Min(failures, 3)), token);
                    if (failures > 0) break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { source.Dispose(); }
    }

    public void Dispose() => Watch([]);

    private sealed class Controller : IDisposable
    {
        private const int MaxBytes = 8 * 1024 * 1024;
        private HttpClient? _http;
        private string _match = "";
        private long _readRules;

        private static HttpClient Connect()
        {
            // Clash Party 2.0.6 appends the session/user and launcher PID. Never guess an HTTP port.
            const string root = @"\\.\pipe\";
            const string prefix = root + @"MihomoParty\mihomo-";
            using var self = Process.GetCurrentProcess();
            int session = self.SessionId;
            var pids = new HashSet<int>();
            foreach (var process in Process.GetProcessesByName("Clash Party"))
            {
                using (process)
                {
                    try { if (process.SessionId == session) pids.Add(process.Id); }
                    catch (InvalidOperationException) { }
                }
            }
            string? pipe = null;
            foreach (var path in Directory.EnumerateFiles(root, "*mihomo*"))
            {
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !int.TryParse(path.AsSpan(path.LastIndexOf('-') + 1), out int pid) || !pids.Contains(pid)) continue;
                if (pipe != null) throw new IOException("存在多个控制器");
                pipe = path[root.Length..];
            }
            if (pipe == null) throw new IOException("未找到控制器");
            var handler = new SocketsHttpHandler
            {
                UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
                ConnectCallback = async (_, token) =>
                {
                    var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut,
                        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                    try { await stream.ConnectAsync(1200, token).ConfigureAwait(false); return stream; }
                    catch { stream.Dispose(); throw; }
                }
            };
            return new HttpClient(handler)
            {
                BaseAddress = new Uri("http://localhost/"), MaxResponseContentBufferSize = MaxBytes
            };
        }

        internal async Task<Dictionary<string,Reading>> ReadAsync(string[] selected, CancellationToken token)
        {
            _http ??= Connect();
            async Task<JsonDocument> Get(string path) =>
                JsonDocument.Parse(await _http.GetByteArrayAsync(path, token));

            string mode;
            using (var config = await Get("configs"))
                mode = Text(config.RootElement, "mode").ToLowerInvariant();
            if (mode == "rule" && selected.Contains("") && (_readRules == 0 ||
                Stopwatch.GetElapsedTime(_readRules).TotalSeconds >= 60))
            {
                using var response = await _http.GetAsync("rules", HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxBytes) throw new HttpRequestException();
                using var stream = await response.Content.ReadAsStreamAsync(token);
                _match = await ReadMatchAsync(stream, token);
                _readRules = Stopwatch.GetTimestamp();
            }

            using var data = await Get("proxies");
            if (!data.RootElement.TryGetProperty("proxies"u8, out var proxies) ||
                proxies.ValueKind != JsonValueKind.Object) throw new JsonException();
            var groups = proxies.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Object &&
                p.Value.TryGetProperty("all"u8, out _) && !p.NameEquals("GLOBAL"u8))
                .Select(p => p.Name).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
            return selected.ToDictionary(key => key, key => Resolve(proxies, mode, key, _match, groups));
        }

        // Keep only the last candidate object and any incomplete token, even for chunked responses.
        private static async Task<string> ReadMatchAsync(Stream stream, CancellationToken token)
        {
            byte[] buffer = new byte[16 * 1024];
            int total = 0, used = 0, parsed = 0, candidate = -1;
            var state = new JsonReaderState();
            bool rules = false;
            string target = "";
            while (true)
            {
                if (used == buffer.Length)
                {
                    if (used >= MaxBytes) throw new HttpRequestException();
                    Array.Resize(ref buffer, used * 2);
                }
                int read = await stream.ReadAsync(buffer.AsMemory(used), token);
                total += read;
                if (total > MaxBytes) throw new HttpRequestException();
                used += read;
                var reader = new Utf8JsonReader(buffer.AsSpan(parsed, used - parsed), read == 0, state);
                while (reader.Read())
                {
                    var kind = reader.TokenType;
                    int start = parsed + (int)reader.TokenStartIndex;
                    if (reader.CurrentDepth == 0 && kind is not (JsonTokenType.StartObject or JsonTokenType.EndObject))
                        throw new JsonException();
                    if (reader.CurrentDepth == 1 && kind == JsonTokenType.PropertyName)
                    {
                        rules = reader.ValueTextEquals("rules"u8);
                        if (rules) target = "";
                    }
                    else if (rules && reader.CurrentDepth == 1 && kind != JsonTokenType.StartArray)
                    {
                        if (kind == JsonTokenType.EndArray && candidate >= 0)
                        {
                            using var last = JsonDocument.Parse(buffer.AsMemory(candidate, start - candidate));
                            if (Text(last.RootElement, "type").Equals("Match", StringComparison.OrdinalIgnoreCase))
                                target = Text(last.RootElement, "proxy");
                        }
                        candidate = -1;
                        rules = false;
                    }
                    else if (rules && reader.CurrentDepth == 2 && kind != JsonTokenType.EndObject)
                        candidate = kind == JsonTokenType.StartObject ? start : -1;
                }
                if (read == 0) return target;
                state = reader.CurrentState;
                parsed += (int)reader.BytesConsumed;
                int discard = candidate >= 0 ? candidate : parsed;
                used -= discard;
                buffer.AsSpan(discard, used).CopyTo(buffer);
                parsed -= discard;
                if (candidate >= 0) candidate = 0;
            }
        }

        public void Dispose() => _http?.Dispose();
    }

    private static string Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static Reading Resolve(JsonElement proxies, string mode, string selected, string fallback, string[] groups)
    {
        string label = mode switch { "global" => "全局", "rule" => selected == "" ? "兜底" : selected, _ => "代理" };
        string name = mode == "global" ? "GLOBAL" : selected.Length > 0 ? selected : fallback;
        var path = new List<string>();
        Reading Show(string value, bool warning = false) => new(label, value, string.Join(" → ", path), groups, warning);
        if (mode == "direct") return Show("直连");
        if (mode is not ("global" or "rule")) return Show("模式不支持", true);
        if (name.Length == 0) return Show("请选择策略组", true);
        while (true)
        {
            if (path.Count >= 32 || path.Contains(name)) return Show("策略组循环", true);
            path.Add(name);
            if (name == "DIRECT") return Show("直连");
            if (name is "REJECT" or "REJECT-DROP") return Show("拒绝连接");
            if (!proxies.TryGetProperty(name, out var proxy) || proxy.ValueKind != JsonValueKind.Object)
                return Show(path.Count == 1 ? "策略组已失效" : "缺少成员", true);
            string type = Text(proxy, "type").ToLowerInvariant();
            if (type == "direct") return Show("直连");
            if (type == "reject") return Show("拒绝连接");
            if (type is "loadbalance" or "load-balance") return Show("负载均衡");
            if (type == "smart") return Show("智能分流");
            if (type == "relay") return Show("链式代理");
            if (type == "") return Show("类型未知", true);
            if (!proxy.TryGetProperty("all", out _) && type is not ("selector" or "urltest" or "fallback"))
            {
                // Do not trigger a probe or present a failed test (0) as a fast response.
                var node = Show(name);
                if (proxy.TryGetProperty("history", out var tests) && tests.ValueKind == JsonValueKind.Array &&
                    tests.GetArrayLength() > 0 && tests[tests.GetArrayLength()-1] is { ValueKind: JsonValueKind.Object } last &&
                    last.TryGetProperty("delay", out var ms) && ms.ValueKind == JsonValueKind.Number &&
                    ms.TryGetInt32(out int delay) && delay > 0 && delay < 65535)
                {
                    bool known = DateTimeOffset.TryParse(Text(last,"time"),out var at);
                    var age = DateTimeOffset.UtcNow - at;
                    return node with { Delay = delay, OldDelay = !known || age.TotalMinutes is < 0 or >= 5,
                        Detail = node.Detail + (known ? $" · 延迟采样 {at.ToLocalTime():MM/dd HH:mm}" : " · 延迟时间未知") };
                }
                return node;
            }
            name = Text(proxy, "now");
            if (name.Length == 0) return Show("无唯一选择", true);
        }
    }
}
