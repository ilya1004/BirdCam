using BirdCam.Application.Training;

namespace BirdCam.Tests;

public sealed class TrainingMetricsReaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "birdcam-metrics-tests",
        Guid.NewGuid().ToString("N"));

    public TrainingMetricsReaderTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void ReadsMetricsOfBestCheckpoint()
    {
        File.WriteAllText(
            Path.Combine(_directory, "metrics.json"),
            """
            {
              "accuracy": 0.4,
              "macro_f1": 0.3,
              "best_epoch": 1,
              "history": [
                { "epoch": 1, "train_loss": 7.0, "val_loss": 8.0, "val_accuracy": 0.4, "macro_f1": 0.3 },
                { "epoch": 2, "train_loss": 2.8, "val_loss": 4.2, "val_accuracy": 0.1, "macro_f1": 0.12 }
              ]
            }
            """);

        var metrics = TrainingMetricsReader.TryReadBest(_directory);

        Assert.NotNull(metrics);
        Assert.Equal(0.4, metrics["val_accuracy"], 3);
        Assert.Equal(8.0, metrics["val_loss"], 3);
        Assert.Equal(0.4, metrics["accuracy"], 3);
        Assert.Equal(0.3, metrics["macro_f1"], 3);
        Assert.Equal(1, metrics["best_epoch"], 3);
    }

    [Fact]
    public void MissingMetricsFile_ReturnsNull()
    {
        Assert.Null(TrainingMetricsReader.TryReadBest(_directory));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // временная папка
        }
    }
}
