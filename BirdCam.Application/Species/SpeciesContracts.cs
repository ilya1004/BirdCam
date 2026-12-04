using System.Text.Json.Serialization;
using System.Text;

namespace BirdCam.Application.Species;

/// <summary>Сколько кропов размечено для одного вида.</summary>
public sealed record SpeciesClassCount(string Name, int Count)
{
    public string Display => $"{Name}: {Count}";
}

/// <summary>Вид птицы в справочнике. Папка всегда на английском.</summary>
public sealed class SpeciesInfo
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string RussianName { get; set; } = string.Empty;

    public string EnglishName { get; set; } = string.Empty;

    public string FolderName { get; set; } = string.Empty;

    public string WikipediaUrl { get; set; } = string.Empty;

    public string EnglishWikipediaUrl { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string? ImageFileName { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(EnglishName)
        ? RussianName
        : $"{RussianName} · {EnglishName}";
}

/// <summary>Данные формы справочника перед сохранением.</summary>
public sealed class SpeciesDraft
{
    public Guid? Id { get; set; }

    public string RussianName { get; set; } = string.Empty;

    public string EnglishName { get; set; } = string.Empty;

    public string FolderName { get; set; } = string.Empty;

    public string WikipediaUrl { get; set; } = string.Empty;

    public string EnglishWikipediaUrl { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public byte[]? ImageBytes { get; set; }

    public string? ImageExtension { get; set; }
}

/// <summary>Данные, полученные из статьи Википедии.</summary>
public sealed record WikipediaSpeciesInfo(
    string RussianName,
    string EnglishName,
    string WikipediaUrl,
    string EnglishWikipediaUrl,
    string Description,
    byte[]? ImageBytes,
    string? ImageExtension);

/// <summary>Вид для ComboBox разметки.</summary>
public sealed record SpeciesOption(string FolderName, string RussianName, string EnglishName)
{
    public string Display => string.IsNullOrWhiteSpace(EnglishName)
        ? RussianName
        : $"{RussianName} ({EnglishName})";

    public override string ToString() => Display;
}

/// <summary>Строка списка размеченных классов.</summary>
public sealed record SpeciesClassRow(string FolderName, string Display, int Count);

/// <summary>Генерация английского имени папки.</summary>
public static class SpeciesNaming
{
    private static readonly Dictionary<char, string> Transliteration = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e",
        ['ё'] = "e", ['ж'] = "zh", ['з'] = "z", ['и'] = "i", ['й'] = "y", ['к'] = "k",
        ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r",
        ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts",
        ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch", ['ъ'] = "", ['ы'] = "y", ['ь'] = "",
        ['э'] = "e", ['ю'] = "yu", ['я'] = "ya"
    };

    public static string Slugify(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var symbol in normalized)
        {
            if (symbol is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(char.ToLowerInvariant(symbol));
                continue;
            }

            if (Transliteration.TryGetValue(char.ToLowerInvariant(symbol), out var latin))
            {
                builder.Append(latin);
                continue;
            }

            if (builder.Length == 0 || builder[^1] == '_')
            {
                continue;
            }

            builder.Append('_');
        }

        var result = builder.ToString().Trim('_');
        while (result.Contains("__", StringComparison.Ordinal))
        {
            result = result.Replace("__", "_", StringComparison.Ordinal);
        }

        return result.Length > 60 ? result[..60].Trim('_') : result;
    }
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
    double LearningRate = 0.0003,
    IReadOnlyList<string>? ExcludedFolders = null);

/// <summary>Установленный классификатор вида.</summary>
public sealed record SpeciesModelInstallResult(
    string ModelFileName,
    string ModelPath,
    IReadOnlyList<string> Classes);

/// <summary>Вид и число его кропов на момент обучения.</summary>
public sealed record SpeciesModelClassUsage(
    string FolderName,
    string RussianName,
    string EnglishName,
    int Count)
{
    [JsonIgnore]
    public string Display => string.IsNullOrWhiteSpace(RussianName)
        ? $"{FolderName}: {Count}"
        : $"{RussianName}: {Count}";
}

/// <summary>Запись о конкретной обученной/установленной версии модели.</summary>
public sealed record SpeciesModelVersion(
    string Id,
    DateTimeOffset TrainedAtUtc,
    DateTimeOffset? InstalledAtUtc,
    string RunName,
    string ModelFileName,
    string? OnnxPath,
    List<SpeciesModelClassUsage> Classes,
    List<string> ExcludedFolders,
    int TrainImages,
    int ValImages,
    int Epochs,
    int Batch,
    int ImageSize,
    double ValidationPercent,
    string Device,
    Dictionary<string, double> Metrics,
    string? Note = null)
{
    [JsonIgnore]
    public string TrainedAtText => TrainedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

    [JsonIgnore]
    public string InstalledText => InstalledAtUtc is null
        ? "не установлена"
        : "установлена " + InstalledAtUtc.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

    [JsonIgnore]
    public string ClassesText => Classes.Count == 0
        ? "виды не указаны"
        : string.Join(" · ", Classes.Select(item => item.Display));

    [JsonIgnore]
    public string ExcludedText => ExcludedFolders.Count == 0
        ? "исключённых видов нет"
        : "исключены: " + string.Join(", ", ExcludedFolders);

    [JsonIgnore]
    public string ParametersText =>
        $"{Epochs} эпох · batch {Batch} · {ImageSize}px · val {ValidationPercent:0}% · device {Device}";

    [JsonIgnore]
    public string ImagesText => $"train {TrainImages} · val {ValImages}";

    [JsonIgnore]
    public string MetricsText
    {
        get
        {
            var accuracy = Metric("val_accuracy") ?? Metric("accuracy");
            var macroF1 = Metric("macro_f1");
            var loss = Metric("val_loss");
            var parts = new List<string>();
            if (accuracy is not null)
            {
                parts.Add($"accuracy {accuracy.Value:P1}");
            }

            if (macroF1 is not null)
            {
                parts.Add($"macro-F1 {macroF1.Value:P1}");
            }

            if (loss is not null)
            {
                parts.Add($"val loss {loss.Value:0.000}");
            }

            return parts.Count == 0 ? "метрик нет" : string.Join(" · ", parts);
        }
    }

    private double? Metric(string name)
        => Metrics.TryGetValue(name, out var value) ? value : null;
}

/// <summary>Данные, которые пишутся в историю после успешного обучения.</summary>
public sealed record SpeciesTrainingRecord(
    string RunName,
    string ModelFileName,
    string? OnnxPath,
    string? RunDirectory,
    DateTimeOffset TrainedAtUtc,
    List<SpeciesModelClassUsage> Classes,
    List<string> ExcludedFolders,
    int TrainImages,
    int ValImages,
    int Epochs,
    int Batch,
    int ImageSize,
    double ValidationPercent,
    string Device,
    Dictionary<string, double> Metrics);
