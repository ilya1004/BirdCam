using System.Text.Json;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Settings;
using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using BirdCam.Application.Training;
using Microsoft.Extensions.Logging;

namespace BirdCam.Application.Services;

/// <summary>
/// Оркестрация классификатора видов: разметка кропов, train/val, обучение
/// EfficientNet-B2 и установка ONNX в приложение.
/// </summary>
public sealed class SpeciesTrainingService : ISpeciesTrainingService
{
    private readonly ISpeciesDatasetService _dataset;
    private readonly ISpeciesTrainingRunner _runner;
    private readonly ISpeciesClassifier _classifier;
    private readonly ISpeciesCatalog _catalog;
    private readonly ISpeciesModelHistory _history;
    private readonly ISettingsProvider _settings;
    private readonly StorageLayout _layout;
    private readonly ILogger<SpeciesTrainingService> _logger;

    public SpeciesTrainingService(
        ISpeciesDatasetService dataset,
        ISpeciesTrainingRunner runner,
        ISpeciesClassifier classifier,
        ISpeciesCatalog catalog,
        ISpeciesModelHistory history,
        ISettingsProvider settings,
        StorageLayout layout,
        ILogger<SpeciesTrainingService> logger)
    {
        _dataset = dataset;
        _runner = runner;
        _classifier = classifier;
        _catalog = catalog;
        _history = history;
        _settings = settings;
        _layout = layout;
        _logger = logger;
    }

    public string SpeciesDirectory => _layout.Species;

    public Task<int> ImportCropsAsync(CancellationToken cancellationToken = default)
        => _dataset.ImportCropsAsync(cancellationToken);

    public Task<SpeciesDatasetAudit> AuditAsync(CancellationToken cancellationToken = default)
        => _dataset.AuditAsync(cancellationToken);

    public Task<IReadOnlyList<SpeciesCrop>> GetUnlabeledAsync(
        int limit = 1,
        CancellationToken cancellationToken = default)
        => _dataset.GetUnlabeledAsync(limit, cancellationToken);

    public Task AddClassAsync(string name, CancellationToken cancellationToken = default)
        => _dataset.AddClassAsync(name, cancellationToken);

    public Task AssignAsync(string fileName, string species, CancellationToken cancellationToken = default)
        => _dataset.AssignAsync(fileName, species, cancellationToken);

    public Task SkipAsync(string fileName, CancellationToken cancellationToken = default)
        => _dataset.SkipAsync(fileName, cancellationToken);

    public Task<int> ResetAssignmentsAsync(CancellationToken cancellationToken = default)
        => _dataset.ResetAssignmentsAsync(cancellationToken);

    public Task<SpeciesSplitResult> PrepareSplitAsync(
        double validationPercent,
        IReadOnlyCollection<string>? excludedFolders = null,
        CancellationToken cancellationToken = default)
        => _dataset.PrepareSplitAsync(validationPercent, excludedFolders, cancellationToken);

    public Task<TrainingEnvironment> DetectEnvironmentAsync(CancellationToken cancellationToken = default)
        => _runner.DetectEnvironmentAsync(cancellationToken);

    public async Task<TrainingResult> TrainAsync(
        SpeciesTrainingOptions options,
        IProgress<TrainingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _runner
            .TrainAsync(options, progress, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success)
        {
            return result;
        }

        var bestMetrics = TrainingMetricsReader.TryReadBest(result.RunDirectory);
        if (bestMetrics is not null)
        {
            result = result with { Metrics = bestMetrics };
        }

        try
        {
            var excluded = (options.ExcludedFolders ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var classes = await BuildClassUsageAsync(excluded, cancellationToken).ConfigureAwait(false);
            var runName = string.IsNullOrWhiteSpace(result.RunDirectory)
                ? "species-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
                : Path.GetFileName(result.RunDirectory);
            var record = new SpeciesTrainingRecord(
                RunName: runName,
                ModelFileName: result.BestOnnxPath is null
                    ? string.Empty
                    : Path.GetFileName(result.BestOnnxPath),
                OnnxPath: result.BestOnnxPath,
                RunDirectory: result.RunDirectory,
                TrainedAtUtc: DateTimeOffset.UtcNow,
                Classes: classes,
                ExcludedFolders: [.. excluded],
                TrainImages: CountImages(Path.Combine(_layout.SpeciesDataset, "train")),
                ValImages: CountImages(Path.Combine(_layout.SpeciesDataset, "val")),
                Epochs: options.Epochs,
                Batch: options.Batch,
                ImageSize: options.ImageSize,
                ValidationPercent: options.ValidationPercent,
                Device: options.Device,
                Metrics: result.Metrics is null
                    ? []
                    : result.Metrics.ToDictionary(
                        item => item.Key,
                        item => item.Value,
                        StringComparer.OrdinalIgnoreCase));

            await _history.RecordTrainingAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Успешное обучение не должно падать из-за ошибки документирования.
            _logger.LogWarning(exception, "Не удалось записать версию классификатора в историю");
        }

        return result;
    }

    public async Task<SpeciesModelInstallResult> InstallAsync(
        string onnxPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(onnxPath);
        if (!File.Exists(onnxPath))
        {
            throw new FileNotFoundException("ONNX-модель не найдена.", onnxPath);
        }

        var fileName = $"species-efficientnet-b2-{DateTime.Now:yyyyMMdd-HHmmss}.onnx";
        var installed = await _runner
            .InstallModelAsync(onnxPath, fileName, cancellationToken)
            .ConfigureAwait(false);

        var classes = ReadClasses(onnxPath);
        if (classes.Count == 0)
        {
            var audit = await _dataset.AuditAsync(cancellationToken).ConfigureAwait(false);
            classes = audit.Classes.Select(item => item.Name).ToList();
        }

        var current = _settings.Current.Clone();
        current.Species ??= new SpeciesSettings();
        current.Species.ModelPath = Path.GetFileName(installed);
        current.Species.Enabled = true;
        await _settings.SaveAsync(current, cancellationToken).ConfigureAwait(false);
        await _classifier.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!_classifier.IsAvailable)
        {
            current.Species.Enabled = false;
            await _settings.SaveAsync(current, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                "Классификатор не загрузился: " + _classifier.Status);
        }

        try
        {
            var usage = await BuildClassUsageAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase), cancellationToken)
                .ConfigureAwait(false);
            var allowed = classes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (allowed.Count > 0)
            {
                usage = usage.Where(item => allowed.Contains(item.FolderName)).ToList();
            }

            await _history
                .RecordInstallAsync(Path.GetFileName(installed), onnxPath, usage, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Не удалось отметить установленную версию классификатора");
        }

        _logger.LogInformation(
            "Классификатор вида установлен: {Path}, классов {Classes}, статус: {Status}",
            installed,
            classes.Count,
            _classifier.Status);

        return new SpeciesModelInstallResult(Path.GetFileName(installed), installed, classes);
    }

    public Task<IReadOnlyList<SpeciesModelVersion>> GetModelVersionsAsync(
        CancellationToken cancellationToken = default)
        => _history.GetAllAsync(cancellationToken);

    private async Task<List<SpeciesModelClassUsage>> BuildClassUsageAsync(
        HashSet<string> excludedFolders,
        CancellationToken cancellationToken)
    {
        var audit = await _dataset.AuditAsync(cancellationToken).ConfigureAwait(false);
        var catalog = await _catalog.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var byFolder = catalog.ToDictionary(item => item.FolderName, StringComparer.OrdinalIgnoreCase);

        return audit.Classes
            .Where(item => !excludedFolders.Contains(item.Name))
            .Select(item =>
            {
                byFolder.TryGetValue(item.Name, out var info);
                return new SpeciesModelClassUsage(
                    item.Name,
                    info?.RussianName ?? item.Name,
                    info?.EnglishName ?? string.Empty,
                    item.Count);
            })
            .ToList();
    }

    private static int CountImages(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        return Directory
            .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Count(path =>
                path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> ReadClasses(string onnxPath)
    {
        try
        {
            var labelsPath = Path.Combine(Path.GetDirectoryName(onnxPath)!, "labels.json");
            if (!File.Exists(labelsPath))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(labelsPath)) ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }
}
