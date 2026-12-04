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
