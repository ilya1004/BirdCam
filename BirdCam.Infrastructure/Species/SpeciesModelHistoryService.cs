using System.Text.Json;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using BirdCam.Application.Training;
using Microsoft.Extensions.Logging;

namespace BirdCam.Infrastructure.Species;

/// <summary>
/// История версий классификатора: species/models/history.json.
/// Каждая успешная тренировка документирует дату, виды и их количество.
/// </summary>
public sealed class SpeciesModelHistoryService : ISpeciesModelHistory
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly StorageLayout _layout;
    private readonly ILogger<SpeciesModelHistoryService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SpeciesModelHistoryService(
        StorageLayout layout,
        ILogger<SpeciesModelHistoryService> logger)
    {
        _layout = layout;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SpeciesModelVersion>> GetAllAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var versions = await LoadAsync(cancellationToken).ConfigureAwait(false);
            return versions
                .Select(WithBestMetrics)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SpeciesModelVersion> RecordTrainingAsync(
        SpeciesTrainingRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var versions = await LoadAsync(cancellationToken).ConfigureAwait(false);
            versions = versions.Select(WithBestMetrics).ToList();
            var runName = string.IsNullOrWhiteSpace(record.RunName)
                ? "species-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
                : record.RunName.Trim();

            var version = new SpeciesModelVersion(
                Id: runName,
                TrainedAtUtc: record.TrainedAtUtc,
                InstalledAtUtc: null,
                RunName: runName,
                ModelFileName: record.ModelFileName,
                OnnxPath: record.OnnxPath,
                Classes: [.. record.Classes],
                ExcludedFolders: [.. record.ExcludedFolders],
                TrainImages: record.TrainImages,
                ValImages: record.ValImages,
                Epochs: record.Epochs,
                Batch: record.Batch,
                ImageSize: record.ImageSize,
                ValidationPercent: record.ValidationPercent,
                Device: record.Device,
                Metrics: new Dictionary<string, double>(record.Metrics, StringComparer.OrdinalIgnoreCase));

            versions.RemoveAll(item => string.Equals(item.RunName, runName, StringComparison.OrdinalIgnoreCase));
            versions.Add(version);
            await SaveAsync(versions, cancellationToken).ConfigureAwait(false);
            await WriteRunMetadataAsync(record.RunDirectory, version, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Записана версия классификатора {Run}: {Classes}",
                runName,
                string.Join(", ", version.Classes.Select(item => $"{item.FolderName}={item.Count}")));
            return version;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SpeciesModelVersion?> RecordInstallAsync(
        string modelFileName,
        string sourceOnnxPath,
        IReadOnlyList<SpeciesModelClassUsage> classes,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var versions = await LoadAsync(cancellationToken).ConfigureAwait(false);
            versions = versions.Select(WithBestMetrics).ToList();
            var match = versions.FirstOrDefault(item =>
                (!string.IsNullOrWhiteSpace(item.OnnxPath) &&
                 string.Equals(
                     Path.GetFullPath(item.OnnxPath),
                     Path.GetFullPath(sourceOnnxPath),
                     StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(item.ModelFileName, modelFileName, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                var trainedAt = File.Exists(sourceOnnxPath)
                    ? new DateTimeOffset(File.GetLastWriteTimeUtc(sourceOnnxPath), TimeSpan.Zero)
                    : DateTimeOffset.UtcNow;
                match = new SpeciesModelVersion(
                    Id: "external-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"),
                    TrainedAtUtc: trainedAt,
                    InstalledAtUtc: DateTimeOffset.UtcNow,
                    RunName: "external",
                    ModelFileName: modelFileName,
                    OnnxPath: sourceOnnxPath,
                    Classes: [.. classes],
                    ExcludedFolders: [],
                    TrainImages: 0,
                    ValImages: 0,
                    Epochs: 0,
                    Batch: 0,
                    ImageSize: 0,
                    ValidationPercent: 0,
                    Device: "external",
                    Metrics: [],
                    Note: "Модель установлена из готового ONNX-файла.");
                versions.Add(match);
            }
            else
            {
                var index = versions.IndexOf(match);
                match = match with
                {
                    InstalledAtUtc = DateTimeOffset.UtcNow,
                    ModelFileName = modelFileName,
                    OnnxPath = sourceOnnxPath
                };
                versions[index] = match;
            }

            await SaveAsync(versions, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Версия классификатора {Model} отмечена установленной", modelFileName);
            return match;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static SpeciesModelVersion WithBestMetrics(SpeciesModelVersion version)
    {
        if (string.IsNullOrWhiteSpace(version.OnnxPath))
        {
            return version;
        }

        var best = TrainingMetricsReader.TryReadBest(Path.GetDirectoryName(version.OnnxPath));
        return best is null
            ? version
            : version with
            {
                Metrics = new Dictionary<string, double>(best, StringComparer.OrdinalIgnoreCase)
            };
    }

    private async Task<List<SpeciesModelVersion>> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_layout.SpeciesModelHistoryFile))
        {
            return [];
        }

        try
        {
            await using var stream = File.OpenRead(_layout.SpeciesModelHistoryFile);
            var versions = await JsonSerializer
                .DeserializeAsync<List<SpeciesModelVersion>>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            return versions is null
                ? []
                : versions
                    .OrderByDescending(item => item.TrainedAtUtc)
                    .ToList();
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            _logger.LogWarning(exception, "Не удалось прочитать историю версий классификатора");
            return [];
        }
    }

    private async Task SaveAsync(
        IReadOnlyList<SpeciesModelVersion> versions,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_layout.SpeciesModels);
        var ordered = versions
            .OrderByDescending(item => item.TrainedAtUtc)
            .ToList();
        var temporary = _layout.SpeciesModelHistoryFile + ".tmp";
        await File.WriteAllTextAsync(
            temporary,
            JsonSerializer.Serialize(ordered, JsonOptions),
            cancellationToken).ConfigureAwait(false);
        File.Move(temporary, _layout.SpeciesModelHistoryFile, overwrite: true);
    }

    private async Task WriteRunMetadataAsync(
        string? runDirectory,
        SpeciesModelVersion version,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(runDirectory) || !Directory.Exists(runDirectory))
        {
            return;
        }

        try
        {
            var path = Path.Combine(runDirectory, "training.json");
            await File.WriteAllTextAsync(
                path,
                JsonSerializer.Serialize(version, JsonOptions),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Не удалось записать training.json для запуска {Run}", runDirectory);
        }
    }
}
