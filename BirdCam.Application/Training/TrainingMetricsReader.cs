using System.Text.Json;

namespace BirdCam.Application.Training;

/// <summary>
/// Достаёт из metrics.json метрики лучшего чекпоинта, а не последней эпохи.
/// Python-скрипт сохраняет best.pt и пересчитывает на нём accuracy/macro-F1,
/// но train/val loss в history относятся к конкретным эпохам.
/// </summary>
public static class TrainingMetricsReader
{
    public static IReadOnlyDictionary<string, double>? TryReadBest(string? runDirectory)
    {
        if (string.IsNullOrWhiteSpace(runDirectory))
        {
            return null;
        }

        var path = Path.Combine(runDirectory, "metrics.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            var bestEpoch = GetInt(root, "best_epoch");
            if (bestEpoch is not null &&
                root.TryGetProperty("history", out var history) &&
                history.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in history.EnumerateArray())
                {
                    if (GetInt(item, "epoch") != bestEpoch)
                    {
                        continue;
                    }

                    Copy(item, values, "train_loss");
                    Copy(item, values, "val_loss");
                    Copy(item, values, "val_accuracy");
                    Copy(item, values, "macro_f1");
                    break;
                }
            }

            Copy(root, values, "accuracy");
            Copy(root, values, "macro_f1");
            if (bestEpoch is not null)
            {
                values["best_epoch"] = bestEpoch.Value;
            }

            if (!values.ContainsKey("val_accuracy") && values.TryGetValue("accuracy", out var accuracy))
            {
                values["val_accuracy"] = accuracy;
            }

            return values.Count == 0 ? null : values;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    private static void Copy(JsonElement source, IDictionary<string, double> target, string name)
    {
        if (source.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) &&
            double.IsFinite(number))
        {
            target[name] = number;
        }
    }

    private static int? GetInt(JsonElement source, string name)
        => source.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number
            : null;
}
