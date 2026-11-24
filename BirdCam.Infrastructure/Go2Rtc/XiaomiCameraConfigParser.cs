using System.Text.Json;
using System.Text.RegularExpressions;

namespace BirdCam.Infrastructure.Go2Rtc;

/// <summary>
/// Разбор streams.c200 в go2rtc.yaml и выбор актуального LAN-IP камеры
/// из ответа go2rtc API /api/xiaomi. Секреты никогда не логируются.
/// </summary>
public static partial class XiaomiCameraConfigParser
{
    /// <summary>Один Xiaomi-источник из конфига go2rtc.</summary>
    public sealed record XiaomiStream(
        string Url,
        string User,
        string Region,
        string Host,
        string Did,
        string? Model);

    public static XiaomiStream? FindStream(string yaml, string streamName)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return null;
        }

        var lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = -1;
        var indent = 0;

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (start < 0)
            {
                var name = trimmed.TrimEnd(':').Trim('"', '\'');
                if (trimmed.EndsWith(':') &&
                    string.Equals(name, streamName, StringComparison.OrdinalIgnoreCase))
                {
                    start = index;
                    indent = line.Length - line.TrimStart().Length;
                }

                continue;
            }

            if (line.Length - line.TrimStart().Length <= indent && !trimmed.StartsWith('-'))
            {
                break;
            }

            if (trimmed.StartsWith("-", StringComparison.Ordinal) &&
                TryParseUrl(trimmed[1..].Trim().Trim('"', '\''), out var stream))
            {
                return stream;
            }
        }

        // Иногда имя потока/строка записаны иначе — если Xiaomi-источник один,
        // используем его. Это безопаснее, чем оставить заведомо неверный IP.
        var urls = UrlRegex().Matches(yaml)
            .Select(match => TryParseUrl(match.Value, out var stream) ? stream : null)
            .Where(stream => stream is not null)
            .Select(stream => stream!)
            .ToList();

        return urls.Count == 1 ? urls[0] : null;
    }

    public static bool TryParseUrl(string url, out XiaomiStream stream)
    {
        stream = null!;
        var match = UrlRegex().Match(url.Trim());
        if (!match.Success)
        {
            return false;
        }

        var query = match.Groups["query"].Value;
        var did = GetQueryValue(query, "did");
        if (string.IsNullOrWhiteSpace(did))
        {
            return false;
        }

        stream = new XiaomiStream(
            match.Value,
            match.Groups["user"].Value,
            match.Groups["region"].Value,
            match.Groups["host"].Value,
            did,
            GetQueryValue(query, "model"));
        return true;
    }

    public static string ReplaceHost(string url, string newHost)
    {
        var at = url.IndexOf('@');
        var question = url.IndexOf('?');
        if (at < 0 || question < at || string.IsNullOrWhiteSpace(newHost))
        {
            return url;
        }

        return url[..(at + 1)] + newHost + url[question..];
    }

    /// <summary>
    /// Возвращает LAN-IP камеры из JSON go2rtc /api/xiaomi. Сначала ищем
    /// совпадение did (это та же камера), затем model, иначе один источник.
    /// </summary>
    public static string? SelectCameraHost(string sourcesJson, string did, string? model)
    {
        if (string.IsNullOrWhiteSpace(sourcesJson))
        {
            return null;
        }

        using var document = JsonDocument.Parse(sourcesJson);
        if (!document.RootElement.TryGetProperty("sources", out var sources) ||
            sources.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? didMatch = null;
        string? modelMatch = null;
        string? single = null;
        var count = 0;

        foreach (var source in sources.EnumerateArray())
        {
            count++;
            var url = source.TryGetProperty("url", out var urlElement) &&
                      urlElement.ValueKind == JsonValueKind.String
                ? urlElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(url) || !TryParseUrl(url, out var parsed))
            {
                continue;
            }

            single = parsed.Host;
            if (string.Equals(parsed.Did, did, StringComparison.Ordinal))
            {
                didMatch = parsed.Host;
            }
            else if (!string.IsNullOrWhiteSpace(model) &&
                     string.Equals(parsed.Model, model, StringComparison.OrdinalIgnoreCase))
            {
                modelMatch = parsed.Host;
            }
        }

        return didMatch ?? modelMatch ?? (count == 1 ? single : null);
    }

    private static string? GetQueryValue(string query, string key)
    {
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            if (string.Equals(part[..separator], key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(part[(separator + 1)..]);
            }
        }

        return null;
    }

    [GeneratedRegex(
        @"xiaomi://(?<user>[^:\s]+):(?<region>[^@\s]+)@(?<host>[^?\s""']+)\?(?<query>[^\s""']+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();
}
