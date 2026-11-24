using System.Collections.ObjectModel;
using System.Reflection;
using BirdCam.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BirdCam.UI.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly GalleryViewModel _gallery;
    private readonly BirdGalleryViewModel _birdGallery;
    private readonly DatasetViewModel _dataset;
    private readonly TrainingViewModel _training;
    private readonly SpeciesViewModel _species;
    private readonly SpeciesCatalogViewModel _catalog;
    private readonly ClassifierViewModel _classifier;

    public MainViewModel(
        LiveViewModel live,
        GalleryViewModel gallery,
        BirdGalleryViewModel birdGallery,
        DatasetViewModel dataset,
        TrainingViewModel training,
        SpeciesViewModel species,
        SpeciesCatalogViewModel catalog,
        ClassifierViewModel classifier,
        SettingsViewModel settings,
        StatusService status)
    {
        Live = live;
        _gallery = gallery;
        _birdGallery = birdGallery;
        _dataset = dataset;
        _training = training;
        _species = species;
        _catalog = catalog;
        _classifier = classifier;
        Settings = settings;
        Status = status;

        NavigationItems =
        [
            new NavigationItem("📹", "Прямой эфир", "live"),
            new NavigationItem("🖼️", "Галерея", "gallery"),
            new NavigationItem("🐦", "Галерея птиц", "birdgallery"),
            new NavigationItem("📊", "Датасет", "dataset"),
            new NavigationItem("📚", "Справочник", "catalog"),
            new NavigationItem("🏷️", "Разметка", "species"),
            new NavigationItem("🧠", "Классификатор", "classifier"),
            new NavigationItem("🎓", "Обучение YOLO", "training"),
            new NavigationItem("⚙️", "Настройки", "settings")
        ];

        VersionText = "BirdCam v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");

        Live.MediaAdded += (_, _) => _ = _gallery.RefreshAsync();
        Live.DatasetAdded += (_, _) => _ = _dataset.RefreshAsync();

        SelectedNavigation = NavigationItems[0];

        _ = _gallery.RefreshAsync();
        _ = _dataset.RefreshAsync();
    }

    public LiveViewModel Live { get; }

    public GalleryViewModel Gallery => _gallery;

    public BirdGalleryViewModel BirdGallery => _birdGallery;

    public DatasetViewModel Dataset => _dataset;

    public TrainingViewModel Training => _training;

    public SpeciesViewModel Species => _species;

    public SpeciesCatalogViewModel Catalog => _catalog;

    public ClassifierViewModel Classifier => _classifier;

    public SettingsViewModel Settings { get; }

    public StatusService Status { get; }

    public string VersionText { get; }

    public ObservableCollection<NavigationItem> NavigationItems { get; }

    [ObservableProperty]
    private NavigationItem? _selectedNavigation;

    [ObservableProperty]
    private object? _currentPage;

    public void NavigateTo(string key)
    {
        var item = NavigationItems.FirstOrDefault(
            navigation => string.Equals(navigation.Key, key, StringComparison.OrdinalIgnoreCase));

        if (item is not null)
        {
            SelectedNavigation = item;
        }
    }

    partial void OnSelectedNavigationChanged(NavigationItem? value)
    {
        CurrentPage = value?.Key switch
        {
            "gallery" => _gallery,
            "birdgallery" => _birdGallery,
            "dataset" => _dataset,
            "catalog" => _catalog,
            "species" => _species,
            "classifier" => _classifier,
            "training" => _training,
            "settings" => Settings,
            _ => Live
        };

        switch (value?.Key)
        {
            case "gallery":
                _ = _gallery.RefreshAsync();
                break;
            case "birdgallery":
                _ = _birdGallery.RefreshAsync();
                break;
            case "dataset":
                _ = _dataset.RefreshAsync();
                break;
            case "catalog":
                _ = _catalog.RefreshAsync();
                break;
            case "species":
                _ = _species.RefreshAsync();
                break;
            case "classifier":
                _ = _classifier.RefreshAsync();
                break;
            case "training":
                _ = _training.RefreshAsync();
                break;
            case "settings":
                Settings.Reload();
                break;
        }
    }
}

