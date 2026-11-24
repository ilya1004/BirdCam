using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Species;
using Microsoft.Extensions.Logging;

namespace BirdCam.Infrastructure.Wikipedia;

/// <summary>
/// Достаёт из статьи Википедии русское/английское название, описание и фото.
/// Используется формой добавления вида; пользователь потом правит поля.
/// </summary>
public sealed partial class WikipediaSpeciesClient : IWikipediaSpeciesLookup, IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger<WikipediaSpeciesClient> _logger;

    public WikipediaSpeciesClient(ILogger<WikipediaSpeciesClient> logger)
    {
        _logger = logger;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("BirdCam", "1.0"));
        _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ru,en;q=0.8");
    }

    public async Task<WikipediaSpeciesInfo> LookupAsync(
        string wikipediaUrl,
        CancellationToken cancellationToken = default)
    {
        var (sourceUri, title, sourceLanguage) = ParseArticleUrl(wikipediaUrl);
        var otherLanguage = sourceLanguage == "ru" ? "en" : "ru";
        var apiHost = $"{sourceLanguage}.wikipedia.org";
        var apiUrl =
            $"https://{apiHost}/w/api.php?action=query&format=json&formatversion=2" +
            "&prop=pageimages%7Cextracts%7Clanglinks%7Cinfo&inprop=url" +
            "&piprop=thumbnail%7Coriginal&pithumbsize=800&explaintext=1&exintro=1&redirects=1" +
            $"&lllang={otherLanguage}&titles={Uri.EscapeDataString(title)}";

        using var document = JsonDocument.Parse(
            await _http.GetStringAsync(apiUrl, cancellationToken).ConfigureAwait(false));
        var pages = document.RootElement.GetProperty("query").GetProperty("pages");
        if (pages.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("Википедия не вернула статью.");
        }

        var page = pages[0];
        if (page.TryGetProperty("missing", out var missing) && missing.ValueKind == JsonValueKind.True)
        {
            throw new InvalidOperationException("Статья не найдена. Проверьте ссылку.");
        }

        var canonicalTitle = GetString(page, "title") ?? title;
        var otherTitle = page.TryGetProperty("langlinks", out var langlinks) &&
                         langlinks.ValueKind == JsonValueKind.Array
            ? langlinks.EnumerateArray()
                .Select(item => GetString(item, "title"))
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            : null;

        var russianName = sourceLanguage == "ru" ? canonicalTitle : otherTitle ?? canonicalTitle;
        var englishName = sourceLanguage == "en" ? canonicalTitle : otherTitle ?? canonicalTitle;

        var wikipediaUrlCanonical = sourceLanguage == "ru"
            ? BuildArticleUrl("ru", canonicalTitle)
            : !string.IsNullOrWhiteSpace(otherTitle)
                ? BuildArticleUrl("ru", otherTitle)
                : sourceUri.AbsoluteUri;
        var englishWikipediaUrl = sourceLanguage == "en"
            ? BuildArticleUrl("en", canonicalTitle)
            : !string.IsNullOrWhiteSpace(otherTitle)
                ? BuildArticleUrl("en", otherTitle)
                : sourceUri.AbsoluteUri;

        var description = NormalizeText(GetString(page, "extract") ?? string.Empty);
        if (description.Length > 4000)
        {
            description = description[..4000].TrimEnd() + "…";
        }

        byte[]? imageBytes = null;
        string? imageExtension = null;
        var imageUrl = GetImageUrl(page);
        if (!string.IsNullOrWhiteSpace(imageUrl))
        {
            try
            {
                imageBytes = await _http.GetByteArrayAsync(imageUrl, cancellationToken).ConfigureAwait(false);
                imageExtension = GetImageExtension(imageUrl);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Не удалось скачать фото вида");
            }
        }

        return new WikipediaSpeciesInfo(
            russianName.Trim(),
            englishName.Trim(),
            wikipediaUrlCanonical,
            englishWikipediaUrl,
            description,
            imageBytes,
            imageExtension);
    }

    public void Dispose() => _http.Dispose();

    private static (Uri Uri, string Title, string Language) ParseArticleUrl(string value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            !uri.Host.EndsWith("wikipedia.org", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Вставьте ссылку вида https://ru.wikipedia.org/wiki/…");
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 ||
            !string.Equals(segments[0], "wiki", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("В ссылке нет статьи /wiki/…");
        }

        var title = Uri.UnescapeDataString(string.Join('/', segments.Skip(1))).Replace('_', ' ').Trim();
        if (title.Length == 0)
        {
            throw new InvalidOperationException("Не удалось определить название статьи.");
        }

        var language = uri.Host.StartsWith("en.", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
        return (uri, title, language);
    }

    private static string BuildArticleUrl(string language, string title)
        => $"https://{language}.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}";

    private static string? GetImageUrl(JsonElement page)
    {
        if (page.TryGetProperty("thumbnail", out var thumbnail) &&
            GetString(thumbnail, "source") is { } thumb)
        {
            return thumb;
        }

        return page.TryGetProperty("original", out var original)
            ? GetString(original, "source")
            : null;
    }

    private static string GetImageExtension(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return ".jpg";
        }

        var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        return extension is ".png" or ".webp" ? extension : ".jpg";
    }

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string NormalizeText(string value)
        => WhitespaceRegex().Replace(value.Replace('\r', ' ').Replace('\n', ' '), " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
