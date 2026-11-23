namespace BirdCam.Domain.ValueObjects;

/// <summary>Одна гипотеза классификатора вида: название и вероятность.</summary>
public sealed record SpeciesScore(string Label, double Confidence);

/// <summary>
/// Результат классификации кропа. IsUnknown=true, если уверенность ниже порога
/// или модель не смогла выбрать вид.
/// </summary>
public sealed record SpeciesPrediction(
    string Label,
    double Confidence,
    bool IsUnknown,
    IReadOnlyList<SpeciesScore> TopK)
{
    public string DisplayLabel => IsUnknown || string.IsNullOrWhiteSpace(Label)
        ? "вид не определён"
        : Label;

    public static SpeciesPrediction Unknown(string label, double confidence, IReadOnlyList<SpeciesScore> topK)
        => new(label, confidence, true, topK);
}
