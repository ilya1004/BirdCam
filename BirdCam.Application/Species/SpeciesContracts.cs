using BirdCam.Application.Training;

namespace BirdCam.Application.Species;

/// <summary>Сколько кропов размечено для одного вида.</summary>
public sealed record SpeciesClassCount(string Name, int Count)
{
    public string Display => $"{Name}: {Count}";
}

/// <summary>Состояние набора кропов для классификатора.</summary>
public sealed record SpeciesDatasetAudit(
    int Unlabeled,
    int Labeled,
    int Skipped,
    IReadOnlyList<SpeciesClassCount> Classes)
{
    public int ClassCount => Classes.Count;

    public int MinClassCount => Classes.Count == 0 ? 0 : Classes.Min(item => item.Count);

    public bool CanTrain => Classes.Count >= 2 && Classes.All(item => item.Count >= 10);
}

/// <summary>Один неразмеченный кроп.</summary>
public sealed record SpeciesCrop(string FileName, string AbsolutePath);

/// <summary>Результат подготовки train/val для EfficientNet.</summary>
public sealed record SpeciesSplitResult(
    string DatasetPath,
    int TrainImages,
    int ValImages,
    IReadOnlyList<SpeciesClassCount> Classes,
    string Message);

/// <summary>Параметры обучения классификатора вида.</summary>
public sealed record SpeciesTrainingOptions(
    int Epochs,
    int Batch,
    int ImageSize,
    string Device,
    int Workers,
    double ValidationPercent,
    double LearningRate = 0.0003);

/// <summary>Установленный классификатор вида.</summary>
public sealed record SpeciesModelInstallResult(
    string ModelFileName,
    string ModelPath,
    IReadOnlyList<string> Classes);
