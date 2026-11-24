using System.Globalization;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using Microsoft.Extensions.Logging;

namespace BirdCam.Infrastructure.Species;

/// <summary>
/// Галерея только размеченных вручную кропов: species/crops/&lt;english_folder&gt;.
/// Никакие неразмеченные или автоматические кропы сюда не попадают.
/// </summary>
public sealed class SpeciesGalleryService : ISpeciesGalleryService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp"
    };

    private readonly StorageLayout _layout;
    private readonly ISpeciesCatalog _catalog;
    private readonly ILogger<SpeciesGalleryService> _logger;

    public SpeciesGalleryService(
        StorageLayout layout,
        ISpeciesCatalog catalog,
        ILogger<SpeciesGalleryService> logger)
    {
        _layout = layout;
        _catalog = catalog;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SpeciesGallerySpecies>> GetSpeciesAsync(
        CancellationToken cancellationToken = default)
    {
        var catalog = await _catalog.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<SpeciesGallerySpecies>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var species in catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            known.Add(species.FolderName);
            result.Add(new SpeciesGallerySpecies(
                species.FolderName,
                species.RussianName,
                species.EnglishName,
                CountImages(species.FolderName)));
        }

        if (Directory.Exists(_layout.SpeciesCrops))
        {
            foreach (var directory in Directory.EnumerateDirectories(_layout.SpeciesCrops))
            {
                var folder = Path.GetFileName(directory);
                if (known.Contains(folder))
                {
                    continue;
                }

                result.Add(new SpeciesGallerySpecies(folder, folder, string.Empty, CountImages(folder)));
            }
        }

        return result
            .OrderBy(item => item.RussianName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<SpeciesGalleryPhoto>> GetPhotosAsync(
        string folderName,
        CancellationToken cancellationToken = default)
    {
        var page = await GetPhotosPageAsync(folderName, 0, 500, SpeciesPhotoSort.Newest, null, null, cancellationToken)
            .ConfigureAwait(false);
        return page.Photos;
    }

    public Task<SpeciesGalleryPage> GetPhotosPageAsync(
        string folderName,
        int offset,
        int limit,
        SpeciesPhotoSort sort = SpeciesPhotoSort.Newest,
        string? search = null,
        DateTimeOffset? fromUtc = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            var folder = SafeFolder(folderName);
            var directory = Path.Combine(_layout.SpeciesCrops, folder);
            if (!Directory.Exists(directory))
            {
                return new SpeciesGalleryPage([], 0);
            }

            var searchText = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
            var photos = Directory
                .EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .Where(path => ImageExtensions.Contains(Path.GetExtension(path)))
                .Select(path => new SpeciesGalleryPhoto(
                    Path.GetFileName(path),
                    path,
                    GetCapturedAt(path)))
                .Where(item => searchText is null ||
                               item.FileName.Contains(searchText, StringComparison.CurrentCultureIgnoreCase))
                .Where(item => fromUtc is null || item.CapturedAtUtc >= fromUtc.Value)
                .ToList();

            photos = sort switch
            {
                SpeciesPhotoSort.Oldest => photos
                    .OrderBy(item => item.CapturedAtUtc)
                    .ThenBy(item => item.FileName, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                SpeciesPhotoSort.Name => photos
                    .OrderBy(item => item.FileName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList(),
                SpeciesPhotoSort.NameDescending => photos
                    .OrderByDescending(item => item.FileName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList(),
                _ => photos
                    .OrderByDescending(item => item.CapturedAtUtc)
                    .ThenBy(item => item.FileName, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };

            var total = photos.Count;
            var safeLimit = Math.Clamp(limit, 1, 500);
            var safeOffset = Math.Clamp(offset, 0, total);
            var page = photos.Skip(safeOffset).Take(safeLimit).ToList();
            _logger.LogDebug(
                "Галерея вида {Folder}: {Count}/{Total} фото, page offset {Offset}, sort {Sort}",
                folder,
                page.Count,
                total,
                safeOffset,
                sort);
            return new SpeciesGalleryPage(page, total);
        }, cancellationToken);

    private int CountImages(string folderName)
    {
        var directory = Path.Combine(_layout.SpeciesCrops, SafeFolder(folderName));
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        return Directory
            .EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Count(path => ImageExtensions.Contains(Path.GetExtension(path)));
    }

    private static string SafeFolder(string folderName)
    {
        var folder = Path.GetFileName(folderName?.Trim() ?? string.Empty);
        if (string.IsNullOrWhiteSpace(folder) ||
            !string.Equals(folder, folderName?.Trim(), StringComparison.OrdinalIgnoreCase) ||
            folder.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Некорректная папка вида.");
        }

        return folder;
    }

    private static DateTimeOffset GetCapturedAt(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        // Формат автосбора: 20261122_161524_295_7111aa_crop
        if (name.Length >= 15 &&
            DateTime.TryParseExact(
                name[..15],
                "yyyyMMdd_HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var timestamp))
        {
            return new DateTimeOffset(timestamp).ToUniversalTime();
        }

        return new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
    }
}
