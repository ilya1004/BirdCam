using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Media;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Species;
using BirdCam.UI.Imaging;
using BirdCam.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BirdCam.UI.ViewModels;

/// <summary>Галерея вручную размеченных кропов по видам с сортировкой, фильтром и страницами.</summary>
public sealed partial class BirdGalleryViewModel : ObservableObject
{
    private readonly ISpeciesGalleryService _gallery;
    private readonly IDialogService _dialogs;
    private readonly StatusService _status;
    private readonly ILogger<BirdGalleryViewModel> _logger;
    private readonly Task _initialRefresh;
    private bool _initialized;
    private bool _suppressSpeciesChanged;
    private int _loadVersion;

    public BirdGalleryViewModel(
        ISpeciesGalleryService gallery,
        IDialogService dialogs,
        StatusService status,
        ILogger<BirdGalleryViewModel> logger)
    {
        _gallery = gallery;
        _dialogs = dialogs;
        _status = status;
        _logger = logger;

        SortOptions =
        [
            new BirdGallerySortOption("Сначала новые", SpeciesPhotoSort.Newest),
            new BirdGallerySortOption("Сначала старые", SpeciesPhotoSort.Oldest),
            new BirdGallerySortOption("Имя А-Я", SpeciesPhotoSort.Name),
            new BirdGallerySortOption("Имя Я-А", SpeciesPhotoSort.NameDescending)
        ];
        DateFilters =
        [
            new BirdGalleryDateFilter("Все время", null),
            new BirdGalleryDateFilter("Сегодня", () => DateTime.Today.ToUniversalTime()),
            new BirdGalleryDateFilter("7 дней", () => DateTime.Today.AddDays(-7).ToUniversalTime()),
            new BirdGalleryDateFilter("30 дней", () => DateTime.Today.AddDays(-30).ToUniversalTime())
        ];

        _selectedSort = SortOptions[0];
        _selectedDateFilter = DateFilters[0];
        _initialized = true;
        _initialRefresh = RefreshAsync();
    }

    public ObservableCollection<SpeciesGallerySpecies> Species { get; } = [];

    public ObservableCollection<BirdPhotoItem> Photos { get; } = [];

    public IReadOnlyList<BirdGallerySortOption> SortOptions { get; }

    public IReadOnlyList<BirdGalleryDateFilter> DateFilters { get; }

    public IReadOnlyList<int> PageSizes { get; } = [20, 50, 100];

    public Task EnsureLoadedAsync() => _initialRefresh;

    [ObservableProperty]
    private SpeciesGallerySpecies? _selectedSpecies;

    [ObservableProperty]
    private BirdPhotoItem? _selectedPhoto;

    [ObservableProperty]
    private BirdGallerySortOption _selectedSort;

    [ObservableProperty]
    private BirdGalleryDateFilter _selectedDateFilter;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private int _pageSize = 50;

    [ObservableProperty]
    private int _currentPage = 1;

    [ObservableProperty]
    private int _totalPages = 1;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private ImageSource? _previewImage;

    [ObservableProperty]
    private string _title = "Выберите вид";

    [ObservableProperty]
    private string _subtitle = "Здесь только фото, размеченные вручную.";

    [ObservableProperty]
    private string _summary = "Видов пока нет";

    [ObservableProperty]
    private string _statusText = "Галерея загружается…";

    [ObservableProperty]
    private string _pageText = "Страница 1 из 1";

    [ObservableProperty]
    private string _totalText = "Всего: 0";

    [ObservableProperty]
    private bool _canPrevious;

    [ObservableProperty]
    private bool _canNext;

    [ObservableProperty]
    private bool _isLoading;

    public bool CanCopy => SelectedPhoto is not null;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        try
        {
            var previousFolder = SelectedSpecies?.FolderName;
            var species = await _gallery.GetSpeciesAsync();
            Species.Clear();
            foreach (var item in species)
            {
                Species.Add(item);
            }

            _suppressSpeciesChanged = true;
            SelectedSpecies = Species.FirstOrDefault(item =>
                string.Equals(item.FolderName, previousFolder, StringComparison.OrdinalIgnoreCase)) ??
                Species.FirstOrDefault();
            _suppressSpeciesChanged = false;

            Summary = Species.Count == 0
                ? "Видов пока нет. Добавьте вид в справочнике и разметьте кропы."
                : $"Видов: {Species.Count} · размеченных фото: {Species.Sum(item => item.PhotoCount)}";
            CurrentPage = 1;
            await LoadPageAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось загрузить галерею птиц");
            _status.Error("Галерея птиц: " + exception.Message);
            StatusText = exception.Message;
        }
        finally
        {
            IsLoading = false;
            UpdatePager();
        }
    }

    [RelayCommand]
    private async Task ApplyFiltersAsync()
    {
        CurrentPage = 1;
        await LoadPageAsync();
    }

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (!CanPrevious)
        {
            return;
        }

        CurrentPage--;
        await LoadPageAsync();
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (!CanNext)
        {
            return;
        }

        CurrentPage++;
        await LoadPageAsync();
    }

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void CopyImage()
    {
        var path = SelectedPhoto?.Photo.AbsolutePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var image = ImageLoader.Load(path);
            if (image is null)
            {
                _status.Error("Не удалось открыть фото для копирования.");
                return;
            }

            Clipboard.SetImage(image);
            _status.Set("Фото скопировано в буфер обмена");
            StatusText = "Фото скопировано — можно вставить в мессенджер.";
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось скопировать фото");
            _status.Error("Копирование фото: " + exception.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void CopyFile()
    {
        var path = SelectedPhoto?.Photo.AbsolutePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var files = new StringCollection { path };
            Clipboard.SetFileDropList(files);
            _status.Set("Файл скопирован в буфер обмена");
            StatusText = "Файл скопирован — можно вставить как вложение.";
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось скопировать файл");
            _status.Error("Копирование файла: " + exception.Message);
        }
    }

    [RelayCommand]
    private void OpenPhoto()
    {
        if (SelectedPhoto is not null)
        {
            _dialogs.OpenFile(SelectedPhoto.Photo.AbsolutePath);
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        var path = SelectedPhoto?.Photo.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            _dialogs.OpenFolder(Path.GetDirectoryName(path) ?? path);
            return;
        }

        if (SelectedSpecies is not null)
        {
            _status.Set("В этом виде пока нет размеченных фото.");
        }
    }

    partial void OnSelectedSpeciesChanged(SpeciesGallerySpecies? value)
    {
        if (!_suppressSpeciesChanged && _initialized && value is not null)
        {
            CurrentPage = 1;
            _ = LoadPageAsync();
        }
    }

    partial void OnSelectedSortChanged(BirdGallerySortOption value)
    {
        if (_initialized)
        {
            CurrentPage = 1;
            _ = LoadPageAsync();
        }
    }

    partial void OnSelectedDateFilterChanged(BirdGalleryDateFilter value)
    {
        if (_initialized)
        {
            CurrentPage = 1;
            _ = LoadPageAsync();
        }
    }

    partial void OnPageSizeChanged(int value)
    {
        if (_initialized)
        {
            CurrentPage = 1;
            _ = LoadPageAsync();
        }
    }

    partial void OnSelectedPhotoChanged(BirdPhotoItem? value)
    {
        PreviewImage = value is null ? null : ImageLoader.Load(value.Photo.AbsolutePath);
        Title = SelectedSpecies?.RussianName ?? value?.FileName ?? "Выберите вид";
        Subtitle = value is null
            ? "Здесь только фото, размеченные вручную."
            : $"{value.Photo.FileName} · {value.DateText}";
        CopyImageCommand.NotifyCanExecuteChanged();
        CopyFileCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanCopy));
    }

    private async Task LoadPageAsync()
    {
        var species = SelectedSpecies;
        if (species is null)
        {
            Photos.Clear();
            SelectedPhoto = null;
            PreviewImage = null;
            TotalCount = 0;
            TotalPages = 1;
            CurrentPage = 1;
            UpdatePager();
            return;
        }

        var version = ++_loadVersion;
        var pageNumber = Math.Max(1, CurrentPage);
        IsLoading = true;
        try
        {
            var fromUtc = SelectedDateFilter?.GetFromUtc();
            var page = await _gallery.GetPhotosPageAsync(
                species.FolderName,
                (pageNumber - 1) * PageSize,
                PageSize,
                SelectedSort.Mode,
                SearchText,
                fromUtc);

            if (version != _loadVersion || !ReferenceEquals(SelectedSpecies, species))
            {
                return;
            }

            TotalCount = page.TotalCount;
            TotalPages = Math.Max(1, (int)Math.Ceiling(TotalCount / (double)PageSize));
            if (CurrentPage > TotalPages)
            {
                CurrentPage = TotalPages;
                await LoadPageAsync();
                return;
            }

            Photos.Clear();
            foreach (var photo in page.Photos)
            {
                Photos.Add(new BirdPhotoItem(photo, ImageLoader.Load(photo.AbsolutePath, 180)));
            }

            SelectedPhoto = Photos.FirstOrDefault();
            StatusText = TotalCount == 0
                ? $"У вида «{species.RussianName}» нет фото по выбранному фильтру."
                : $"Показано {Photos.Count} из {TotalCount} · {species.RussianName}";
            UpdatePager();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось загрузить страницу галереи");
            _status.Error("Галерея птиц: " + exception.Message);
            StatusText = exception.Message;
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsLoading = false;
            }
        }
    }

    private void UpdatePager()
    {
        PageText = $"Страница {CurrentPage} из {TotalPages}";
        TotalText = $"Всего: {TotalCount}";
        CanPrevious = CurrentPage > 1;
        CanNext = CurrentPage < TotalPages;
    }
}

/// <summary>Карточка фото в списке галереи.</summary>
public sealed class BirdPhotoItem(SpeciesGalleryPhoto photo, ImageSource? thumbnail)
{
    public SpeciesGalleryPhoto Photo { get; } = photo;

    public ImageSource? Thumbnail { get; } = thumbnail;

    public string FileName => Photo.FileName;

    public string DateText => Photo.CapturedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

    public override string ToString() => $"{DateText} · {FileName}";
}

public sealed record BirdGallerySortOption(string Display, SpeciesPhotoSort Mode)
{
    public override string ToString() => Display;
}

public sealed record BirdGalleryDateFilter(string Display, Func<DateTime>? FromUtc)
{
    public DateTimeOffset? GetFromUtc()
        => FromUtc is null ? null : new DateTimeOffset(FromUtc()).ToUniversalTime();

    public override string ToString() => Display;
}
