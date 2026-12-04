namespace BirdCam.Application.Storage;

/// <summary>
/// Раскладка папок внутри корня хранилища. Пути в БД хранятся относительно этого корня.
/// </summary>
public sealed class StorageLayout
{
    public StorageLayout(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new ArgumentException("Не задан корневой путь хранилища.", nameof(rootPath));
        }

        Root = Path.GetFullPath(rootPath);
    }

    public string Root { get; }

    public string Media => Path.Combine(Root, "media");

    public string Snapshots => Path.Combine(Media, "snapshots");

    public string Clips => Path.Combine(Media, "clips");

    public string Thumbnails => Path.Combine(Media, "thumbs");

    public string Dataset => Path.Combine(Root, "dataset");

    public string DatasetImages => Path.Combine(Dataset, "images");

    public string DatasetLabels => Path.Combine(Dataset, "labels");

    public string DatasetCrops => Path.Combine(Dataset, "crops");

    public string Models => Path.Combine(Root, "models");

    /// <summary>Рабочая папка обучения: скрипт, окружение, журналы и запуски.</summary>
    public string Training => Path.Combine(Root, "training");

    public string TrainingRuns => Path.Combine(Training, "runs");

    public string TrainingLogs => Path.Combine(Training, "logs");

    public string TrainingVenv => Path.Combine(Training, "venv");

    /// <summary>Данные и запуски классификатора видов.</summary>
    public string Species => Path.Combine(Root, "species");

    public string SpeciesUnlabeled => Path.Combine(Species, "unlabeled");

    public string SpeciesSkipped => Path.Combine(Species, "skipped");

    public string SpeciesCrops => Path.Combine(Species, "crops");

    public string SpeciesImages => Path.Combine(Species, "images");

    public string SpeciesCatalogFile => Path.Combine(Species, "species.json");

    public string SpeciesDataset => Path.Combine(Species, "dataset");

    public string SpeciesRuns => Path.Combine(Species, "runs");

    public string SpeciesLogs => Path.Combine(Species, "logs");

    public string SpeciesModels => Path.Combine(Species, "models");

    public string SpeciesModelHistoryFile => Path.Combine(SpeciesModels, "history.json");

    public string Logs => Path.Combine(Root, "logs");

    public string Database => Path.Combine(Root, "birdcam.db");

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Snapshots);
        Directory.CreateDirectory(Clips);
        Directory.CreateDirectory(Thumbnails);
        Directory.CreateDirectory(DatasetImages);
        Directory.CreateDirectory(DatasetLabels);
        Directory.CreateDirectory(DatasetCrops);
        Directory.CreateDirectory(Models);
        Directory.CreateDirectory(Training);
        Directory.CreateDirectory(TrainingRuns);
        Directory.CreateDirectory(TrainingLogs);
        Directory.CreateDirectory(Species);
        Directory.CreateDirectory(SpeciesUnlabeled);
        Directory.CreateDirectory(SpeciesSkipped);
        Directory.CreateDirectory(SpeciesCrops);
        Directory.CreateDirectory(SpeciesImages);
        Directory.CreateDirectory(SpeciesDataset);
        Directory.CreateDirectory(SpeciesRuns);
        Directory.CreateDirectory(SpeciesLogs);
        Directory.CreateDirectory(SpeciesModels);
        Directory.CreateDirectory(Logs);
    }
}
