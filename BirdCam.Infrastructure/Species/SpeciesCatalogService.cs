using System.Text.Encodings.Web;
using System.Text.Json;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using Microsoft.Extensions.Logging;

namespace BirdCam.Infrastructure.Species;

/// <summary>
/// Справочник видов в species/species.json. Папки обучения всегда английские;
/// русское название хранится только для отображения.
/// </summary>
public sealed class SpeciesCatalogService : ISpeciesCatalog
{
    private readonly StorageLayout _layout;
    private readonly ILogger<SpeciesCatalogService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private List<SpeciesInfo> _cache = [];
    private bool _loaded;

    public SpeciesCatalogService(StorageLayout layout, ILogger<SpeciesCatalogService> logger)
    {
        _layout = layout;
        _logger = logger;
    }

    public event EventHandler? Changed;

    public async Task<IReadOnlyList<SpeciesInfo>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            return _cache.Select(Clone).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SpeciesInfo?> FindByFolderAsync(
        string folderName,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            return _cache
                .Where(item => string.Equals(item.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
                .Select(Clone)
                .FirstOrDefault();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SpeciesInfo> SaveAsync(
        SpeciesDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureLoaded();

            var russian = draft.RussianName?.Trim() ?? string.Empty;
            var english = draft.EnglishName?.Trim() ?? string.Empty;
            if (russian.Length == 0)
            {
                throw new InvalidOperationException("Русское название вида не заполнено.");
            }

            if (english.Length == 0)
            {
                throw new InvalidOperationException("Английское название вида не заполнено.");
            }

            var folder = SpeciesNaming.Slugify(
                string.IsNullOrWhiteSpace(draft.FolderName) ? english : draft.FolderName);
            if (folder.Length == 0)
            {
                throw new InvalidOperationException("Не удалось получить английское имя папки.");
            }

            var existing = draft.Id is { } id
                ? _cache.FirstOrDefault(item => item.Id == id)
                : null;
            if (draft.Id is { } missingId && existing is null)
            {
                throw new InvalidOperationException("Вид не найден в справочнике.");
            }

            var duplicate = _cache.FirstOrDefault(item =>
                item.Id != existing?.Id &&
                string.Equals(item.FolderName, folder, StringComparison.OrdinalIgnoreCase));
            if (duplicate is not null)
            {
                throw new InvalidOperationException(
                    $"Папка «{folder}» уже занята видом «{duplicate.RussianName}».");
            }

            if (existing is not null &&
                !string.Equals(existing.FolderName, folder, StringComparison.OrdinalIgnoreCase))
            {
                MoveClassFolder(existing.FolderName, folder);
                MoveImageToFolder(existing, folder);
            }

            var imageFileName = existing?.ImageFileName;
            if (draft.ImageBytes is { Length: > 0 } imageBytes)
            {
                if (imageBytes.Length > 12 * 1024 * 1024)
                {
                    throw new InvalidOperationException("Фото больше 12 МБ.");
                }

                var extension = NormalizeExtension(draft.ImageExtension, existing?.ImageFileName);
                Directory.CreateDirectory(_layout.SpeciesImages);
                var newImageName = folder + extension;
                var imagePath = Path.Combine(_layout.SpeciesImages, newImageName);
                await File.WriteAllBytesAsync(imagePath, imageBytes, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(imageFileName) &&
                    !string.Equals(imageFileName, newImageName, StringComparison.OrdinalIgnoreCase))
                {
                    DeleteImage(imageFileName);
                }

                imageFileName = newImageName;
            }

            Directory.CreateDirectory(Path.Combine(_layout.SpeciesCrops, folder));

            var now = DateTimeOffset.UtcNow;
            var info = new SpeciesInfo
            {
                Id = existing?.Id ?? Guid.NewGuid(),
                RussianName = russian,
                EnglishName = english,
                FolderName = folder,
                WikipediaUrl = draft.WikipediaUrl?.Trim() ?? string.Empty,
                EnglishWikipediaUrl = draft.EnglishWikipediaUrl?.Trim() ?? string.Empty,
                Description = draft.Description?.Trim() ?? string.Empty,
                ImageFileName = imageFileName,
                CreatedAtUtc = existing?.CreatedAtUtc ?? now,
                UpdatedAtUtc = now
            };

            var list = _cache.ToList();
            if (existing is null)
            {
                list.Add(info);
            }
            else
            {
                var index = list.FindIndex(item => item.Id == existing.Id);
                list[index] = info;
            }

            SaveFile(list);
            _cache = list;
            _logger.LogInformation("Вид сохранён: {Russian} ({Folder})", info.RussianName, info.FolderName);
            return Clone(info);
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            var info = _cache.FirstOrDefault(item => item.Id == id);
            if (info is null)
            {
                return;
            }

            var classDirectory = Path.Combine(_layout.SpeciesCrops, info.FolderName);
            if (Directory.Exists(classDirectory) && Directory.EnumerateFiles(classDirectory).Any())
            {
                throw new InvalidOperationException(
                    "В папке вида есть размеченные кропы. Сначала переназначьте или удалите их.");
            }

            if (Directory.Exists(classDirectory))
            {
                Directory.Delete(classDirectory, recursive: true);
            }

            DeleteImage(info.ImageFileName);
            var list = _cache.Where(item => item.Id != id).ToList();
            SaveFile(list);
            _cache = list;
            _logger.LogInformation("Вид удалён: {Russian} ({Folder})", info.RussianName, info.FolderName);
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public string? GetImagePath(string? imageFileName)
    {
        if (string.IsNullOrWhiteSpace(imageFileName))
        {
            return null;
        }

        var path = Path.Combine(_layout.SpeciesImages, Path.GetFileName(imageFileName));
        return File.Exists(path) ? path : null;
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        if (!File.Exists(_layout.SpeciesCatalogFile))
        {
            _cache = [];
            return;
        }

        try
        {
            _cache = JsonSerializer.Deserialize<List<SpeciesInfo>>(
                    File.ReadAllText(_layout.SpeciesCatalogFile),
                    _jsonOptions) ?? [];
            _cache = _cache.Where(item => !string.IsNullOrWhiteSpace(item.FolderName)).ToList();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось прочитать справочник видов");
            _cache = [];
        }
    }

    private void SaveFile(List<SpeciesInfo> list)
    {
        Directory.CreateDirectory(_layout.Species);
        var temp = _layout.SpeciesCatalogFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(list, _jsonOptions));
        File.Move(temp, _layout.SpeciesCatalogFile, overwrite: true);
    }

    private void MoveClassFolder(string oldFolder, string newFolder)
    {
        var oldDirectory = Path.Combine(_layout.SpeciesCrops, oldFolder);
        var newDirectory = Path.Combine(_layout.SpeciesCrops, newFolder);
        if (!Directory.Exists(oldDirectory))
        {
            return;
        }

        if (Directory.Exists(newDirectory))
        {
            throw new InvalidOperationException(
                $"Папка «{newFolder}» уже существует. Удалите или переназначьте её сначала.");
        }

        Directory.Move(oldDirectory, newDirectory);
    }

    private void MoveImageToFolder(SpeciesInfo existing, string newFolder)
    {
        if (string.IsNullOrWhiteSpace(existing.ImageFileName))
        {
            return;
        }

        var oldPath = Path.Combine(_layout.SpeciesImages, existing.ImageFileName);
        if (!File.Exists(oldPath))
        {
            return;
        }

        var extension = Path.GetExtension(existing.ImageFileName);
        var newName = newFolder + extension;
        if (string.Equals(existing.ImageFileName, newName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var newPath = Path.Combine(_layout.SpeciesImages, newName);
        File.Move(oldPath, newPath, overwrite: true);
        existing.ImageFileName = newName;
    }

    private void DeleteImage(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return;
        }

        var path = Path.Combine(_layout.SpeciesImages, Path.GetFileName(fileName));
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static string NormalizeExtension(string? requested, string? existingName)
    {
        var extension = (requested ?? Path.GetExtension(existingName) ?? ".jpg").ToLowerInvariant();
        if (extension == ".jpeg")
        {
            extension = ".jpg";
        }

        return extension is ".jpg" or ".png" or ".webp" ? extension : ".jpg";
    }

    private static SpeciesInfo Clone(SpeciesInfo item)
        => new()
        {
            Id = item.Id,
            RussianName = item.RussianName,
            EnglishName = item.EnglishName,
            FolderName = item.FolderName,
            WikipediaUrl = item.WikipediaUrl,
            EnglishWikipediaUrl = item.EnglishWikipediaUrl,
            Description = item.Description,
            ImageFileName = item.ImageFileName,
            CreatedAtUtc = item.CreatedAtUtc,
            UpdatedAtUtc = item.UpdatedAtUtc
        };
}
