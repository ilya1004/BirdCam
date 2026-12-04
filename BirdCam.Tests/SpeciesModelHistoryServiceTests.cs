using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using BirdCam.Infrastructure.Species;
using Microsoft.Extensions.Logging.Abstractions;

namespace BirdCam.Tests;

public sealed class SpeciesModelHistoryServiceTests : IDisposable
{
    private readonly string _root;
    private readonly StorageLayout _layout;
    private readonly SpeciesModelHistoryService _history;

    public SpeciesModelHistoryServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "birdcam-history-tests", Guid.NewGuid().ToString("N"));
        _layout = new StorageLayout(_root);
        _layout.EnsureCreated();
        _history = new SpeciesModelHistoryService(_layout, NullLogger<SpeciesModelHistoryService>.Instance);
    }

    [Fact]
    public async Task TrainingRecord_DocumentsDateAndSpeciesCounts()
    {
        var runDirectory = Path.Combine(_layout.SpeciesRuns, "species-20261204-190000");
        Directory.CreateDirectory(runDirectory);
        var onnx = Path.Combine(runDirectory, "best.onnx");
        await File.WriteAllBytesAsync(onnx, [0xFF]);

        await _history.RecordTrainingAsync(new SpeciesTrainingRecord(
            RunName: "species-20261204-190000",
            ModelFileName: "best.onnx",
            OnnxPath: onnx,
            RunDirectory: runDirectory,
            TrainedAtUtc: new DateTimeOffset(2026, 12, 4, 19, 0, 0, TimeSpan.Zero),
            Classes:
            [
                new SpeciesModelClassUsage("great_tit", "Синица", "Great tit", 120),
                new SpeciesModelClassUsage("blue_tit", "Лазоревка", "Eurasian blue tit", 45)
            ],
            ExcludedFolders: ["sparrow"],
            TrainImages: 132,
            ValImages: 33,
            Epochs: 40,
            Batch: 16,
            ImageSize: 260,
            ValidationPercent: 20,
            Device: "0",
            Metrics: new Dictionary<string, double> { ["val_accuracy"] = 0.95 }));

        var versions = await _history.GetAllAsync();
        var version = Assert.Single(versions);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 19, 0, 0, TimeSpan.Zero), version.TrainedAtUtc);
        Assert.Equal(2, version.Classes.Count);
        Assert.Contains(version.Classes, item => item.FolderName == "great_tit" && item.Count == 120);
        Assert.Contains("sparrow", version.ExcludedFolders);
        Assert.Null(version.InstalledAtUtc);
        Assert.True(File.Exists(_layout.SpeciesModelHistoryFile));
        Assert.True(File.Exists(Path.Combine(runDirectory, "training.json")));

        var installed = await _history.RecordInstallAsync(
            "species-efficientnet-b2-20261204-190100.onnx",
            onnx,
            version.Classes);
        Assert.NotNull(installed);
        Assert.NotNull(installed.InstalledAtUtc);
        Assert.Equal("species-efficientnet-b2-20261204-190100.onnx", installed.ModelFileName);
        Assert.Equal(
            "species-efficientnet-b2-20261204-190100.onnx",
            Assert.Single(await _history.GetAllAsync()).ModelFileName);
    }

    [Fact]
    public async Task ExternalInstall_IsDocumented()
    {
        var source = Path.Combine(_root, "external.onnx");
        await File.WriteAllBytesAsync(source, [0xFF]);

        var installed = await _history.RecordInstallAsync(
            "external-installed.onnx",
            source,
            [new SpeciesModelClassUsage("great_tit", "Синица", "Great tit", 10)]);

        Assert.NotNull(installed);
        Assert.Equal("external", installed.RunName);
        Assert.NotNull(installed.InstalledAtUtc);
        var version = Assert.Single(await _history.GetAllAsync());
        Assert.Equal("external-installed.onnx", version.ModelFileName);
        Assert.Contains("ONNX", version.Note ?? string.Empty);
    }

    [Fact]
    public async Task History_ReplacesFinalEpochMetricsWithBestCheckpoint()
    {
        var run = Path.Combine(_layout.SpeciesRuns, "species-best-metrics");
        Directory.CreateDirectory(run);
        var onnx = Path.Combine(run, "best.onnx");
        await File.WriteAllBytesAsync(onnx, [0xFF]);
        await File.WriteAllTextAsync(
            Path.Combine(run, "metrics.json"),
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

        await _history.RecordTrainingAsync(new SpeciesTrainingRecord(
            RunName: "species-best-metrics",
            ModelFileName: "best.onnx",
            OnnxPath: onnx,
            RunDirectory: run,
            TrainedAtUtc: DateTimeOffset.UtcNow,
            Classes: [new SpeciesModelClassUsage("great_tit", "Синица", "Great tit", 10)],
            ExcludedFolders: [],
            TrainImages: 8,
            ValImages: 2,
            Epochs: 2,
            Batch: 4,
            ImageSize: 260,
            ValidationPercent: 20,
            Device: "cpu",
            Metrics: new Dictionary<string, double>
            {
                ["val_accuracy"] = 0.1,
                ["val_loss"] = 4.2,
                ["macro_f1"] = 0.12
            }));

        var version = Assert.Single(await _history.GetAllAsync());
        Assert.Equal(0.4, version.Metrics["val_accuracy"], 3);
        Assert.Equal(8.0, version.Metrics["val_loss"], 3);
        Assert.Equal(0.3, version.Metrics["macro_f1"], 3);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // временная папка
        }
    }
}
