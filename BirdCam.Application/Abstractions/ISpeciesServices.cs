using BirdCam.Application.Species;
using BirdCam.Application.Training;
using BirdCam.Domain.ValueObjects;

namespace BirdCam.Application.Abstractions;

/// <summary>Второй этап: классификация вида по кропу, найденному детектором.</summary>
public interface ISpeciesClassifier
{
    bool IsAvailable { get; }

    string Status { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<SpeciesPrediction?> ClassifyAsync(
        VideoFrame frame,
        BoundingBox box,
        CancellationToken cancellationToken = default);
}

/// <summary>Разметка кропов по видам и подготовка train/val для EfficientNet.</summary>
public interface ISpeciesDatasetService
{
    string UnlabeledDirectory { get; }

    string ClassesDirectory { get; }

    Task<int> ImportCropsAsync(CancellationToken cancellationToken = default);

    Task<SpeciesDatasetAudit> AuditAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SpeciesCrop>> GetUnlabeledAsync(
        int limit = 1,
        CancellationToken cancellationToken = default);

    Task AddClassAsync(string name, CancellationToken cancellationToken = default);

    Task AssignAsync(string fileName, string species, CancellationToken cancellationToken = default);

    Task SkipAsync(string fileName, CancellationToken cancellationToken = default);

    Task<int> ResetAssignmentsAsync(CancellationToken cancellationToken = default);

    Task<SpeciesSplitResult> PrepareSplitAsync(
        double validationPercent,
        IReadOnlyCollection<string>? excludedFolders = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Справочник видов: русское/английское название, английская папка, фото, Википедия.</summary>
public interface ISpeciesCatalog
{
    event EventHandler? Changed;

    Task<IReadOnlyList<SpeciesInfo>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<SpeciesInfo?> FindByFolderAsync(string folderName, CancellationToken cancellationToken = default);

    Task<SpeciesInfo> SaveAsync(SpeciesDraft draft, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    string? GetImagePath(string? imageFileName);
}

/// <summary>Загрузка карточки вида из статьи Википедии.</summary>
public interface IWikipediaSpeciesLookup
{
    Task<WikipediaSpeciesInfo> LookupAsync(string wikipediaUrl, CancellationToken cancellationToken = default);
}

/// <summary>Галерея вручную размеченных кропов по видам.</summary>
public interface ISpeciesGalleryService
{
    Task<IReadOnlyList<SpeciesGallerySpecies>> GetSpeciesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SpeciesGalleryPhoto>> GetPhotosAsync(
        string folderName,
        CancellationToken cancellationToken = default);

    Task<SpeciesGalleryPage> GetPhotosPageAsync(
        string folderName,
        int offset,
        int limit,
        SpeciesPhotoSort sort = SpeciesPhotoSort.Newest,
        string? search = null,
        DateTimeOffset? fromUtc = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Python-обучение EfficientNet-B2 и экспорт в ONNX.</summary>
public interface ISpeciesTrainingRunner
{
    Task<TrainingEnvironment> DetectEnvironmentAsync(CancellationToken cancellationToken = default);

    Task<TrainingResult> TrainAsync(
        SpeciesTrainingOptions options,
        IProgress<TrainingProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<string> InstallModelAsync(
        string onnxPath,
        string fileName,
        CancellationToken cancellationToken = default);
}

/// <summary>История обученных и установленных версий классификатора.</summary>
public interface ISpeciesModelHistory
{
    Task<IReadOnlyList<SpeciesModelVersion>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<SpeciesModelVersion> RecordTrainingAsync(
        SpeciesTrainingRecord record,
        CancellationToken cancellationToken = default);

    Task<SpeciesModelVersion?> RecordInstallAsync(
        string modelFileName,
        string sourceOnnxPath,
        IReadOnlyList<SpeciesModelClassUsage> classes,
        CancellationToken cancellationToken = default);
}

/// <summary>Сценарий классификатора вида: разметка, обучение, установка.</summary>
public interface ISpeciesTrainingService
{
    string SpeciesDirectory { get; }

    Task<int> ImportCropsAsync(CancellationToken cancellationToken = default);

    Task<SpeciesDatasetAudit> AuditAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SpeciesCrop>> GetUnlabeledAsync(
        int limit = 1,
        CancellationToken cancellationToken = default);

    Task AddClassAsync(string name, CancellationToken cancellationToken = default);

    Task AssignAsync(string fileName, string species, CancellationToken cancellationToken = default);

    Task SkipAsync(string fileName, CancellationToken cancellationToken = default);

    Task<int> ResetAssignmentsAsync(CancellationToken cancellationToken = default);

    Task<SpeciesSplitResult> PrepareSplitAsync(
        double validationPercent,
        IReadOnlyCollection<string>? excludedFolders = null,
        CancellationToken cancellationToken = default);

    Task<TrainingEnvironment> DetectEnvironmentAsync(CancellationToken cancellationToken = default);

    Task<TrainingResult> TrainAsync(
        SpeciesTrainingOptions options,
        IProgress<TrainingProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<SpeciesModelInstallResult> InstallAsync(
        string onnxPath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SpeciesModelVersion>> GetModelVersionsAsync(
        CancellationToken cancellationToken = default);
}
