using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace WorkStation;

// Retain only display fields. Account identifiers, grouping keys and raw errors stay in Parse.
internal sealed class QuotaReadings
{
    private sealed record Item(string Key, string Value, DateTimeOffset? ReadAt, DateTimeOffset? AsOf,
        string Issue, DateTimeOffset? ResetsAt = null, bool Weekly = false);

    private readonly List<Item> _money = [], _windows = [];
    private readonly DateTimeOffset _received = DateTimeOffset.UtcNow;
    private bool _failed;
    internal Dictionary<string, (string Value, string Info)> Balances { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, (string Value, string Info)> Windows { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal string[] BalanceSources { get; private set; } = [];
    internal string[] WindowNames { get; private set; } = [];
    internal string Status { get; private set; } = "未读取";
    internal DateTimeOffset NextChange { get; private set; } = DateTimeOffset.MaxValue;

    internal static QuotaReadings Parse(JsonElement rows)
    {
        if (rows.ValueKind == JsonValueKind.Object)
            rows = Get(rows, "quotas") is { ValueKind: JsonValueKind.Array } list ? list : Get(rows, "data");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException();
        var result = new QuotaReadings();
        var groups = new HashSet<(string Source, string Provider, string Field, string Id)>();
        int failed = 0, unsupported = 0, deferred = 0;
        DateTimeOffset? oldest = null;
        foreach (var row in rows.EnumerateArray())
        {
            string error = Text(row, "error"), readError = Text(row, "readError");
            bool delayed = Flag(row, "readDeferred");
            bool unavailable = Unsupported(error) || Unsupported(readError);
            if (unavailable) unsupported++;
            else if (error.Length > 0 || readError.Length > 0) failed++;
            if (delayed) deferred++;
            if (error.Length > 0) continue;

            string provider = Display(row, "provider");
            if (provider.Length == 0) provider = "未知供应商";
            string issue = unavailable ? "不支持" : readError.Length > 0 ? "读取失败" : delayed ? "暂缓读取" : "";
            var read = Time(row, "readAt");
            var asOf = Time(row, "asOf");
            int before = result._money.Count + result._windows.Count;
            string balance = Display(row, "balance");
            if (balance.Length > 0)
            {
                string field = Text(row, "sharedBalance").Length > 0 ? "sharedBalance" : "creditsPool";
                string id = Text(row, field);
                if (id.Length == 0 || groups.Add((Text(row, "from"), provider, field, id)))
                    result._money.Add(new(provider, balance, read, asOf, issue));
            }
            if (Get(row, "windows") is { ValueKind: JsonValueKind.Array } windows)
            {
                foreach (var window in windows.EnumerateArray())
                {
                    string name = Display(window, "name");
                    if (name.Length == 0) continue;
                    string value = "—";
                    if (Time(window, "notReadSince") != null) value = "未读取";
                    else if (Flag(window, "unlimited")) value = "不限量";
                    else if (Flag(window, "text")) value = Display(window, "display");
                    else if (Get(window, "remaining") is { ValueKind: JsonValueKind.Number } n &&
                        n.TryGetDouble(out double left) && left is >= 0 and <= 100)
                        value = left.ToString("0.#", CultureInfo.InvariantCulture) + "%";
                    bool weekly = provider.Equals("codex", StringComparison.OrdinalIgnoreCase) && IsWeekly(name);
                    result._windows.Add(new($"{provider} · {name}", value.Length > 0 ? value : "—",
                        read, asOf, issue, Time(window, "resetsAt"), weekly));
                }
            }
            if (before != result._money.Count + result._windows.Count && (read ?? asOf) is { } stamp &&
                (oldest == null || stamp < oldest)) oldest = stamp;
        }
        result.Status = oldest is { } time ? $"读取 {time.ToLocalTime():MM/dd HH:mm}" :
            result._money.Count + result._windows.Count > 0 ? "已读取" : "暂无可用数据";
        if (unsupported > 0) result.Status += $" · {unsupported} 不支持";
        if (failed > 0) result.Status += $" · {failed} 失败";
        if (deferred > 0) result.Status += $" · {deferred} 暂缓";
        result.Format(result._received);
        result.BalanceSources = result.Balances.Keys.Where(s => s.Length > 0).ToArray();
        result.WindowNames = result.Windows.Keys.Where(s => s.Length > 0).ToArray();
        return result;
    }

    // Cache both the short and detailed labels between actual state changes.
    internal void Format(DateTimeOffset now, bool failed = false)
    {
        _failed |= failed;
        NextChange = DateTimeOffset.MaxValue;
        Fill(_money, Balances, false);
        Fill(_windows, Windows, true);

        void Fill(List<Item> items, Dictionary<string, (string Value, string Info)> output, bool windows)
        {
            var rendered = items.Select(item =>
            {
                var stamp = item.ReadAt ?? item.AsOf ?? _received;
                if (item.AsOf is { } asOf && asOf < stamp) stamp = asOf;
                var age = now - stamp;
                bool stale = _failed || item.Issue.Length != 0 || age.TotalMinutes >= 5;
                if (!stale && age >= TimeSpan.Zero && stamp.AddMinutes(5) < NextChange) NextChange = stamp.AddMinutes(5);
                string value = item.Value;
                if (item.ResetsAt is { } reset)
                {
                    if (reset <= now) value = "待刷新";
                    else if (reset < NextChange) NextChange = reset;
                }
                if (stale && value != "—") value += " (过期)";
                string info = $"{item.Key}   {value}";
                if (item.Issue.Length > 0) info += " · " + item.Issue;
                if (item.ReadAt is { } read) info += $" · 读取 {read.ToLocalTime():MM/dd HH:mm}";
                if (item.AsOf is { } at && item.ReadAt != at) info += $" · 截至 {at.ToLocalTime():MM/dd HH:mm}";
                if (item.ResetsAt is { } t) info += $" · 重置 {t.ToLocalTime():MM/dd HH:mm}";
                return (item.Key, item.Weekly, Value: value, Info: info);
            }).ToArray();
            foreach (var group in rendered.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                output[group.Key] = (string.Join(" · ", group.Select(x => x.Value)), string.Join("\n", group.Select(x => x.Info)));
            var chosen = windows ? rendered.Where(x => x.Weekly).ToArray() : rendered;
            if (chosen.Length > 0)
                output[""] = (string.Join(" · ", chosen.Select(x => x.Value)), string.Join("\n", chosen.Select(x => x.Info)));
        }
    }

    private static bool IsWeekly(string name)
    {
        string n = name.ToLowerInvariant().Replace(" ", "");
        return n is "7days" or "7day" or "7d" or "168h" or "7天" or "1w" or "1week" or "week"
            or "每周" or "一周" or "1周" || n.StartsWith("weekly", StringComparison.Ordinal)
            || n.StartsWith('周') || n.Contains("每周");
    }

    private static bool Unsupported(string error) => error.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
        || error.Contains("not support", StringComparison.OrdinalIgnoreCase) || error.Contains("不支持")
        || error.Contains("not implemented", StringComparison.OrdinalIgnoreCase)
        || error.Contains("no support", StringComparison.OrdinalIgnoreCase);
    private static JsonElement Get(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
    private static string Text(JsonElement obj, string key) =>
        Get(obj, key) is { ValueKind: JsonValueKind.String } s ? s.GetString()!.Trim() : "";
    private static string Display(JsonElement obj, string key)
    {
        string value = Text(obj, key);
        return value.Length > 160 || value.Contains('@') || value.Contains("://") || value.Any(char.IsControl) ? "" : value;
    }
    private static bool Flag(JsonElement obj, string key) => Get(obj, key).ValueKind == JsonValueKind.True;
    private static DateTimeOffset? Time(JsonElement obj, string key) =>
        Get(obj, key) is { ValueKind: JsonValueKind.String } s && s.TryGetDateTimeOffset(out var t) && t != default ? t : null;
}
