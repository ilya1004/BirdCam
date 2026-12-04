using BirdCam.Application.Storage;
using BirdCam.Application.Species;
using BirdCam.Infrastructure.Species;
using Microsoft.Extensions.Logging.Abstractions;

namespace BirdCam.Tests;

public sealed class SpeciesDatasetServiceTests : IDisposable
{
    private readonly string _root;
    private readonly StorageLayout _layout;
    private readonly SpeciesDatasetService _service;

    public SpeciesDatasetServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "birdcam-species-tests", Guid.NewGuid().ToString("N"));
        _layout = new StorageLayout(_root);
        _layout.EnsureCreated();
        _service = new SpeciesDatasetService(_layout, NullLogger<SpeciesDatasetService>.Instance);
    }

    [Fact]
    public async Task Import_And_Assign_LabelsCrops()
    {
        for (var index = 0; index < 5; index++)
        {
            File.WriteAllBytes(
                Path.Combine(_layout.DatasetCrops, $"20260101_12000{index}_000_test{index}_crop.jpg"),
                [0xFF, 0xD8, 0xFF, 0xD9]);
        }

        Assert.Equal(5, await _service.ImportCropsAsync());
        Assert.Equal(5, (await _service.AuditAsync()).Unlabeled);

        await _service.AddClassAsync("great_tit");
        await _service.AddClassAsync("sparrow");

        var crops = await _service.GetUnlabeledAsync(2);
        Assert.Equal(2, crops.Count);
        await _service.AssignAsync(crops[0].FileName, "great_tit");
        await _service.AssignAsync(crops[1].FileName, "great_tit");

        var remaining = await _service.GetUnlabeledAsync(10);
        await _service.AssignAsync(remaining[0].FileName, "great_tit");
        await _service.AssignAsync(remaining[1].FileName, "sparrow");
        await _service.AssignAsync(remaining[2].FileName, "sparrow");

        var audit = await _service.AuditAsync();
        Assert.Equal(0, audit.Unlabeled);
        Assert.Equal(5, audit.Labeled);
        Assert.Equal(2, audit.ClassCount);
        Assert.Equal(3, audit.Classes.Single(item => item.Name == "great_tit").Count);
        Assert.Equal(2, audit.Classes.Single(item => item.Name == "sparrow").Count);

        // Повторный импорт не должен возвращать размеченные кропы в очередь.
        Assert.Equal(0, await _service.ImportCropsAsync());
    }

    [Fact]
    public async Task PrepareSplit_CreatesTrainAndValPerClass()
    {
        for (var index = 0; index < 6; index++)
        {
            var name = $"20260101_12000{index}_000_test{index}_crop.jpg";
            File.WriteAllBytes(Path.Combine(_layout.DatasetCrops, name), [0xFF, 0xD8, 0xFF, 0xD9]);
        }

        await _service.ImportCropsAsync();
        await _service.AddClassAsync("great_tit");
        await _service.AddClassAsync("sparrow");
        var crops = await _service.GetUnlabeledAsync(6);
        for (var index = 0; index < 6; index++)
        {
            await _service.AssignAsync(crops[index].FileName, index < 3 ? "great_tit" : "sparrow");
        }

        var split = await _service.PrepareSplitAsync(20);

        Assert.Equal(4, split.TrainImages);
        Assert.Equal(2, split.ValImages);
        Assert.True(Directory.Exists(Path.Combine(_layout.SpeciesDataset, "train", "great_tit")));
        Assert.True(Directory.Exists(Path.Combine(_layout.SpeciesDataset, "val", "sparrow")));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_layout.SpeciesDataset, "val", "great_tit")));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_layout.SpeciesDataset, "val", "sparrow")));
    }

    [Fact]
    public async Task PrepareSplit_ExcludesSelectedClasses()
    {
        for (var index = 0; index < 9; index++)
        {
            var name = $"20260101_12000{index}_000_test{index}_crop.jpg";
            File.WriteAllBytes(Path.Combine(_layout.DatasetCrops, name), [0xFF, 0xD8, 0xFF, 0xD9]);
        }

        await _service.ImportCropsAsync();
        await _service.AddClassAsync("great_tit");
        await _service.AddClassAsync("sparrow");
        await _service.AddClassAsync("blue_tit");
        var crops = await _service.GetUnlabeledAsync(9);
        for (var index = 0; index < 9; index++)
        {
            var species = index switch
            {
                < 3 => "great_tit",
                < 6 => "sparrow",
                _ => "blue_tit"
            };
            await _service.AssignAsync(crops[index].FileName, species);
        }

        var split = await _service.PrepareSplitAsync(20, ["sparrow"]);

        Assert.Equal(2, split.Classes.Count);
        Assert.DoesNotContain(split.Classes, item => item.Name == "sparrow");
        Assert.False(Directory.Exists(Path.Combine(_layout.SpeciesDataset, "train", "sparrow")));
        Assert.False(Directory.Exists(Path.Combine(_layout.SpeciesDataset, "val", "sparrow")));
    }

    [Fact]
    public async Task ResetAssignments_ReturnsCropsToUnlabeled()
    {
        for (var index = 0; index < 4; index++)
        {
            File.WriteAllBytes(
                Path.Combine(_layout.DatasetCrops, $"20260101_12000{index}_000_test{index}_crop.jpg"),
                [0xFF, 0xD8, 0xFF, 0xD9]);
        }

        await _service.ImportCropsAsync();
        await _service.AddClassAsync("great_tit");
        var crops = await _service.GetUnlabeledAsync(4);
        foreach (var crop in crops)
        {
            await _service.AssignAsync(crop.FileName, "great_tit");
        }

        Assert.Equal(4, (await _service.AuditAsync()).Labeled);
        var moved = await _service.ResetAssignmentsAsync();

        var audit = await _service.AuditAsync();
        Assert.Equal(4, moved);
        Assert.Equal(0, audit.Labeled);
        Assert.Equal(4, audit.Unlabeled);
        Assert.Empty(audit.Classes);
        Assert.False(Directory.Exists(Path.Combine(_layout.SpeciesDataset, "train")));
    }

    [Fact]
    public async Task PrepareSplit_RejectsSingleClass()
    {
        File.WriteAllBytes(Path.Combine(_layout.DatasetCrops, "20260101_120000_000_a_crop.jpg"), [0xFF, 0xD8]);
        await _service.ImportCropsAsync();
        await _service.AddClassAsync("great_tit");
        var crop = (await _service.GetUnlabeledAsync(1)).Single();
        await _service.AssignAsync(crop.FileName, "great_tit");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.PrepareSplitAsync(20));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // временная папка может остаться
        }
    }
}
