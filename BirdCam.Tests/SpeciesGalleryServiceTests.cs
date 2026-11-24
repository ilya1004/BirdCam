using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using BirdCam.Infrastructure.Species;
using Microsoft.Extensions.Logging.Abstractions;

namespace BirdCam.Tests;

public sealed class SpeciesGalleryServiceTests : IDisposable
{
    private readonly string _root;
    private readonly StorageLayout _layout;
    private readonly SpeciesCatalogService _catalog;
    private readonly SpeciesGalleryService _gallery;

    public SpeciesGalleryServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "birdcam-gallery-tests", Guid.NewGuid().ToString("N"));
        _layout = new StorageLayout(_root);
        _layout.EnsureCreated();
        _catalog = new SpeciesCatalogService(_layout, NullLogger<SpeciesCatalogService>.Instance);
        _gallery = new SpeciesGalleryService(
            _layout,
            _catalog,
            NullLogger<SpeciesGalleryService>.Instance);
    }

    [Fact]
    public async Task Gallery_ReturnsOnlyManuallyLabeledCrops()
    {
        await _catalog.SaveAsync(new SpeciesDraft
        {
            RussianName = "Синица",
            EnglishName = "Great tit",
            FolderName = "great_tit"
        });

        var folder = Path.Combine(_layout.SpeciesCrops, "great_tit");
        await File.WriteAllBytesAsync(Path.Combine(folder, "20261122_101500_1_crop.jpg"), [0xFF]);
        await File.WriteAllBytesAsync(Path.Combine(folder, "20261122_101600_2_crop.jpg"), [0xFF]);
        await File.WriteAllBytesAsync(Path.Combine(_layout.SpeciesUnlabeled, "20261122_101700_3_crop.jpg"), [0xFF]);

        var species = await _gallery.GetSpeciesAsync();
        var tit = Assert.Single(species);
        Assert.Equal("great_tit", tit.FolderName);
        Assert.Equal(2, tit.PhotoCount);

        var photos = await _gallery.GetPhotosAsync("great_tit");
        Assert.Equal(2, photos.Count);
        Assert.DoesNotContain(photos, item => item.FileName.Contains("101700"));
        Assert.All(photos, item => Assert.EndsWith("_crop.jpg", item.FileName));
    }

    [Fact]
    public async Task Gallery_RejectsFolderTraversal()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _gallery.GetPhotosAsync("../unlabeled"));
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
