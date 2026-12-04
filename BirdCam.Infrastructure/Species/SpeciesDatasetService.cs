using System.Globalization;
using System.Text.RegularExpressions;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using Microsoft.Extensions.Logging;

namespace BirdCam.Infrastructure.Species;

/// <summary>
/// Работа с кропами для классификатора вида: импорт из автосбора, разметка
/// по папкам species/crops/&lt;вид&gt; и подготовка train/val для EfficientNet.
/// </summary>
public sealed partial class SpeciesDatasetService : ISpeciesDatasetService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp"
    };

    private readonly StorageLayout _layout;
    private readonly ILogger<SpeciesDatasetService> _logger;

    public SpeciesDatasetService(StorageLayout layout, ILogger<SpeciesDatasetService> logger)
    {
        _layout = layout;
        _logger = logger;
    }

    public string UnlabeledDirectory => _layout.SpeciesUnlabeled;

    public string ClassesDirectory => _layout.SpeciesCrops;

    [GeneratedRegex(@"^(?<date>\d{8})_(?<time>\d{6})")]
    private static partial Regex TimestampRegex();

    public Task<int> ImportCropsAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => ImportCore(cancellationToken), cancellationToken);

    public Task<SpeciesDatasetAudit> AuditAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => AuditCore(cancellationToken), cancellationToken);

    public Task<IReadOnlyList<SpeciesCrop>> GetUnlabeledAsync(
        int limit = 1,
        CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            ImportCore(cancellationToken);
            return (IReadOnlyList<SpeciesCrop>)Directory
                .EnumerateFiles(_layout.SpeciesUnlabeled, "*", SearchOption.TopDirectoryOnly)
                .Where(path => ImageExtensions.Contains(Path.GetExtension(path)))
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .Take(Math.Clamp(limit, 1, 500))
                .Select(path => new SpeciesCrop(Path.GetFileName(path), path))
                .ToList();
        }, cancellationToken);

    public Task AddClassAsync(string name, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            var className = SanitizeClassName(name);
            if (className.Length == 0)
            {
                throw new InvalidOperationException("Название вида не может быть пустым.");
            }

            Directory.CreateDirectory(Path.Combine(_layout.SpeciesCrops, className));
            _logger.LogInformation("Добавлен класс вида: {Class}", className);
        }, cancellationToken);

    public Task AssignAsync(string fileName, string species, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            var safeFileName = SafeFileName(fileName);
            var className = SanitizeClassName(species);
            if (className.Length == 0)
            {
                throw new InvalidOperationException("Сначала выберите или создайте вид.");
            }

            var source = Path.Combine(_layout.SpeciesUnlabeled, safeFileName);
            if (!File.Exists(source))
            {
                source = Path.Combine(_layout.DatasetCrops, safeFileName);
            }

            if (!File.Exists(source))
            {
                throw new FileNotFoundException("Кроп не найден.", safeFileName);
            }

            var classDirectory = Path.Combine(_layout.SpeciesCrops, className);
            Directory.CreateDirectory(classDirectory);

            var target = Path.Combine(classDirectory, safeFileName);
            if (File.Exists(target))
            {
                target = Path.Combine(
                    classDirectory,
                    Path.GetFileNameWithoutExtension(safeFileName) + "-" + Guid.NewGuid().ToString("N")[..6] +
                    Path.GetExtension(safeFileName));
            }

            File.Move(source, target);
            _logger.LogInformation("Кроп {File} размечен как {Class}", safeFileName, className);
        }, cancellationToken);

    public Task SkipAsync(string fileName, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            var safeFileName = SafeFileName(fileName);
            var source = Path.Combine(_layout.SpeciesUnlabeled, safeFileName);
            if (!File.Exists(source))
            {
                return;
            }

            Directory.CreateDirectory(_layout.SpeciesSkipped);
            var target = Path.Combine(_layout.SpeciesSkipped, safeFileName);
            if (File.Exists(target))
            {
                target = Path.Combine(
                    _layout.SpeciesSkipped,
                    Path.GetFileNameWithoutExtension(safeFileName) + "-" + Guid.NewGuid().ToString("N")[..6] +
                    Path.GetExtension(safeFileName));
            }

            File.Move(source, target);
        }, cancellationToken);

    public Task<int> ResetAssignmentsAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => ResetAssignmentsCore(cancellationToken), cancellationToken);

    public Task<SpeciesSplitResult> PrepareSplitAsync(
        double validationPercent,
        IReadOnlyCollection<string>? excludedFolders = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => PrepareSplitCore(validationPercent, excludedFolders, cancellationToken), cancellationToken);

    private int ImportCore(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_layout.SpeciesUnlabeled);
        if (!Directory.Exists(_layout.DatasetCrops))
        {
            return 0;
        }

        // Уже размеченные/пропущенные файлы не должны снова попадать в очередь.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(_layout.SpeciesUnlabeled, "*", SearchOption.TopDirectoryOnly))
        {
            known.Add(Path.GetFileName(path));
        }

        if (Directory.Exists(_layout.SpeciesSkipped))
        {
            foreach (var path in Directory.EnumerateFiles(_layout.SpeciesSkipped, "*", SearchOption.TopDirectoryOnly))
            {
                known.Add(Path.GetFileName(path));
            }
        }

        if (Directory.Exists(_layout.SpeciesCrops))
        {
            foreach (var directory in Directory.EnumerateDirectories(_layout.SpeciesCrops))
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    known.Add(Path.GetFileName(path));
                }
            }
        }

        var imported = 0;
        foreach (var source in Directory.EnumerateFiles(_layout.DatasetCrops, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ImageExtensions.Contains(Path.GetExtension(source)))
            {
                continue;
            }

            var fileName = Path.GetFileName(source);
            if (!known.Add(fileName))
            {
                continue;
            }

            var target = Path.Combine(_layout.SpeciesUnlabeled, fileName);
            File.Copy(source, target);
            imported++;
        }

        if (imported > 0)
        {
            _logger.LogInformation("Импортировано кропов для разметки: {Count}", imported);
        }

        return imported;
    }

    private SpeciesDatasetAudit AuditCore(CancellationToken cancellationToken)
    {
        ImportCore(cancellationToken);

        var unlabeled = CountFiles(_layout.SpeciesUnlabeled);
        var skipped = CountFiles(_layout.SpeciesSkipped);

        var classes = new List<SpeciesClassCount>();
        var labeled = 0;

        if (Directory.Exists(_layout.SpeciesCrops))
        {
            foreach (var directory in Directory.EnumerateDirectories(_layout.SpeciesCrops))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = CountFiles(directory);
                var name = Path.GetFileName(directory);
                classes.Add(new SpeciesClassCount(name, count));
                labeled += count;
            }
        }

        return new SpeciesDatasetAudit(
            unlabeled,
            labeled,
            skipped,
            classes.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
    }

    private int ResetAssignmentsCore(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_layout.SpeciesUnlabeled);
        var moved = 0;

        if (Directory.Exists(_layout.SpeciesCrops))
        {
            foreach (var directory in Directory.EnumerateDirectories(_layout.SpeciesCrops))
            {
                foreach (var source in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ImageExtensions.Contains(Path.GetExtension(source)))
                    {
                        continue;
                    }

                    var target = UniquePath(Path.Combine(_layout.SpeciesUnlabeled, Path.GetFileName(source)));
                    File.Move(source, target);
                    moved++;
                }

                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (IOException exception)
                {
                    _logger.LogWarning(exception, "Не удалось удалить папку вида {Folder}", directory);
                }
            }
        }

        if (Directory.Exists(_layout.SpeciesDataset))
        {
            Directory.Delete(_layout.SpeciesDataset, recursive: true);
        }

        Directory.CreateDirectory(_layout.SpeciesDataset);
        _logger.LogInformation("Разметка видов сброшена, кропов возвращено: {Count}", moved);
        return moved;
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var suffix = 2;
        var candidate = Path.Combine(directory, $"{name}-{suffix}{extension}");
        while (File.Exists(candidate))
        {
            suffix++;
            candidate = Path.Combine(directory, $"{name}-{suffix}{extension}");
        }

        return candidate;
    }

    private SpeciesSplitResult PrepareSplitCore(
        double validationPercent,
        IReadOnlyCollection<string>? excludedFolders,
        CancellationToken cancellationToken)
    {
        var audit = AuditCore(cancellationToken);
        var excluded = new HashSet<string>(excludedFolders ?? [], StringComparer.OrdinalIgnoreCase);
        var usableClasses = audit.Classes
            .Where(item => item.Count > 0 && !excluded.Contains(item.Name))
            .ToList();
        if (usableClasses.Count < 2)
        {
            throw new InvalidOperationException(
                "Для обучения нужно минимум 2 вида. Проверьте, что не все виды исключены.");
        }

        var trainDirectory = Path.Combine(_layout.SpeciesDataset, "train");
        var valDirectory = Path.Combine(_layout.SpeciesDataset, "val");
        ResetDirectory(trainDirectory);
        ResetDirectory(valDirectory);

        var percent = Math.Clamp(validationPercent, 10, 40);
        var trainTotal = 0;
        var valTotal = 0;

        foreach (var species in usableClasses)
        {
            var sourceDirectory = Path.Combine(_layout.SpeciesCrops, species.Name);
            var files = Directory
                .EnumerateFiles(sourceDirectory, "*", SearchOption.TopDirectoryOnly)
                .Where(path => ImageExtensions.Contains(Path.GetExtension(path)))
                .OrderBy(ParseTimestamp)
                .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (files.Count < 2)
            {
                throw new InvalidOperationException(
                    $"Для вида «{species.Name}» нужно хотя бы 2 кропа, сейчас {files.Count}.");
            }

            var valCount = Math.Clamp(
                (int)Math.Round(files.Count * percent / 100d),
                1,
                files.Count - 1);

            var trainClassDirectory = Path.Combine(trainDirectory, species.Name);
            var valClassDirectory = Path.Combine(valDirectory, species.Name);
            Directory.CreateDirectory(trainClassDirectory);
            Directory.CreateDirectory(valClassDirectory);

            for (var index = 0; index < files.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetDirectory = index < files.Count - valCount ? trainClassDirectory : valClassDirectory;
                File.Copy(files[index], Path.Combine(targetDirectory, Path.GetFileName(files[index])), overwrite: true);
            }

            trainTotal += files.Count - valCount;
            valTotal += valCount;
            _logger.LogInformation(
                "Сплит вида {Class}: train {Train}, val {Val}",
                species.Name,
                files.Count - valCount,
                valCount);
        }

        var classCounts = usableClasses
            .Select(item =>
            {
                var train = Directory.Exists(Path.Combine(trainDirectory, item.Name))
                    ? CountFiles(Path.Combine(trainDirectory, item.Name))
                    : 0;
                var val = Directory.Exists(Path.Combine(valDirectory, item.Name))
                    ? CountFiles(Path.Combine(valDirectory, item.Name))
                    : 0;
                return new SpeciesClassCount(item.Name, train + val);
            })
            .ToList();

        return new SpeciesSplitResult(
            _layout.SpeciesDataset,
            trainTotal,
            valTotal,
            classCounts,
            $"train {trainTotal}, val {valTotal}: {classCounts.Count} классов");
    }

    private static DateTime ParseTimestamp(string path)
    {
        var match = TimestampRegex().Match(Path.GetFileName(path));
        if (match.Success &&
            DateTime.TryParseExact(
                match.Groups["date"].Value + match.Groups["time"].Value,
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var timestamp))
        {
            return timestamp;
        }

        return File.GetLastWriteTime(path);
    }

    private static int CountFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        return Directory
            .EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Count(path => ImageExtensions.Contains(Path.GetExtension(path)));
    }

    private static void ResetDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        Directory.CreateDirectory(directory);
    }

    private static string SafeFileName(string fileName)
    {
        var safe = Path.GetFileName(fileName?.Trim() ?? string.Empty);
        if (safe.Length == 0 || safe.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Некорректное имя файла кропа.");
        }

        return safe;
    }

    internal static string SanitizeClassName(string? name)
        => SpeciesNaming.Slugify(name);
}
