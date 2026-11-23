namespace BirdCam.Domain.ValueObjects;

/// <summary>
/// Результат детекции одной птицы на кадре. Label — класс детектора,
/// Species — необязательный результат отдельного классификатора вида.
/// </summary>
public sealed record DetectedBird(string Label, double Confidence, BoundingBox Box)
{
    public SpeciesPrediction? Species { get; init; }

    /// <summary>Что показывать пользователю: вид, если он определён, иначе класс детектора.</summary>
    public string DisplayLabel => Species is { IsUnknown: false } && !string.IsNullOrWhiteSpace(Species.Label)
        ? Species.Label
        : LocalizeDetectorLabel(Label);

    public double DisplayConfidence => Species is { IsUnknown: false }
        ? Species.Confidence
        : Confidence;

    private static string LocalizeDetectorLabel(string label)
        => string.Equals(label, "bird", StringComparison.OrdinalIgnoreCase) ? "птица" : label;
}
