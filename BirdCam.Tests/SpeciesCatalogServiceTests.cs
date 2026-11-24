using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using BirdCam.Infrastructure.Species;
using Microsoft.Extensions.Logging.Abstractions;

namespace BirdCam.Tests;

public sealed class SpeciesCatalogServiceTests : IDisposable
{
    private readonly string _root;
    private readonly StorageLayout _layout;
    private readonly SpeciesCatalogService _service;

    public SpeciesCatalogServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "birdcam-catalog-tests", Guid.NewGuid().ToString("N"));
        _layout = new StorageLayout(_root);
        _layout.EnsureCreated();
        _service = new SpeciesCatalogService(_layout, NullLogger<SpeciesCatalogService>.Instance);
    }

    [Fact]
    public async Task Save_UsesEnglishFolder_AndStoresImage()
    {
        var saved = await _service.SaveAsync(new SpeciesDraft
        {
            RussianName = "Большая синица",
            EnglishName = "Great tit",
            FolderName = "Great Tit",
            WikipediaUrl = "https://ru.wikipedia.org/wiki/Большая_синица",
            Description = "Тестовое описание",
            ImageBytes = [1, 2, 3, 4],
            ImageExtension = ".png"
        });

        Assert.Equal("great_tit", saved.FolderName);
        Assert.True(Directory.Exists(Path.Combine(_layout.SpeciesCrops, "great_tit")));
        Assert.True(File.Exists(_layout.SpeciesCatalogFile));
        Assert.NotNull(_service.GetImagePath(saved.ImageFileName));

        var all = await _service.GetAllAsync();
        Assert.Single(all);
        Assert.Equal("Большая синица", all[0].RussianName);
    }

    [Fact]
    public async Task Rename_MovesClassFolderAndImage()
    {
        var saved = await _service.SaveAsync(new SpeciesDraft
        {
            RussianName = "Большая синица",
            EnglishName = "Great tit",
            FolderName = "great_tit",
            ImageBytes = [1, 2, 3],
            ImageExtension = ".jpg"
        });
        await File.WriteAllBytesAsync(
            Path.Combine(_layout.SpeciesCrops, saved.FolderName, "crop.jpg"),
            [0xFF]);

        var updated = await _service.SaveAsync(new SpeciesDraft
        {
            Id = saved.Id,
            RussianName = "Большая синица",
            EnglishName = "Great tit",
            FolderName = "parus_major"
        });

        Assert.Equal("parus_major", updated.FolderName);
        Assert.False(Directory.Exists(Path.Combine(_layout.SpeciesCrops, "great_tit")));
        Assert.True(File.Exists(Path.Combine(_layout.SpeciesCrops, "parus_major", "crop.jpg")));
        Assert.Equal("parus_major.jpg", updated.ImageFileName);
        Assert.NotNull(_service.GetImagePath(updated.ImageFileName));
    }

    [Fact]
    public async Task Delete_RejectsNonEmptyClassFolder()
    {
        var saved = await _service.SaveAsync(new SpeciesDraft
        {
            RussianName = "Большая синица",
            EnglishName = "Great tit"
        });
        await File.WriteAllBytesAsync(
            Path.Combine(_layout.SpeciesCrops, saved.FolderName, "crop.jpg"),
            [0xFF]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.DeleteAsync(saved.Id));
    }

    [Fact]
    public void Slugify_ProducesAsciiFolder()
    {
        Assert.Equal("eurasian_blue_tit", SpeciesNaming.Slugify("Eurasian blue tit"));
        Assert.Equal("bolshaya_sinitsa", SpeciesNaming.Slugify("Большая синица"));
        Assert.Equal("great_tit", SpeciesNaming.Slugify("  Great   Tit!  "));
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
