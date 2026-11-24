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

/// <summary>Галерея вручную размеченных кропов по видам.</summary>
public sealed partial class BirdGalleryViewModel : ObservableObject
{
    private readonly ISpeciesGalleryService _gallery;
    private readonly IDialogService _dialogs;
    private readonly StatusService _status;
    private readonly ILogger<BirdGalleryViewModel> _logger;
    private readonly Task _initialRefresh;
    private bool _suppressSpeciesChanged;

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
        _initialRefresh = RefreshAsync();
    }

    public ObservableCollection<SpeciesGallerySpecies> Species { get; } = [];

    public ObservableCollection<BirdPhotoItem> Photos { get; } = [];

    public Task EnsureLoadedAsync() => _initialRefresh;

    [ObservableProperty]
    private SpeciesGallerySpecies? _selectedSpecies;

    [ObservableProperty]
    private BirdPhotoItem? _selectedPhoto;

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
            StatusText = Species.Count == 0
                ? "Нет размеченных фото."
                : "Выберите вид.";
            await LoadPhotosAsync();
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
        }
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
        if (!_suppressSpeciesChanged && value is not null)
        {
            _ = LoadPhotosAsync();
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

    private async Task LoadPhotosAsync()
    {
        var species = SelectedSpecies;
        if (species is null)
        {
            Photos.Clear();
            SelectedPhoto = null;
            PreviewImage = null;
            return;
        }

        try
        {
            var photos = await _gallery.GetPhotosAsync(species.FolderName);
            if (!ReferenceEquals(SelectedSpecies, species))
            {
                return;
            }

            Photos.Clear();
            foreach (var photo in photos)
            {
                Photos.Add(new BirdPhotoItem(photo, ImageLoader.Load(photo.AbsolutePath, 180)));
            }

            SelectedPhoto = Photos.FirstOrDefault();
            StatusText = Photos.Count == 0
                ? $"У вида «{species.RussianName}» пока нет размеченных фото."
                : $"Фото: {Photos.Count} · {species.RussianName}";
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось загрузить фото вида");
            _status.Error("Галерея птиц: " + exception.Message);
            StatusText = exception.Message;
        }
    }
}

/// <summary>Карточка фото в списке галереи.</summary>
public sealed class BirdPhotoItem(SpeciesGalleryPhoto photo, ImageSource? thumbnail)
{
    public SpeciesGalleryPhoto Photo { get; } = photo;

    public ImageSource? Thumbnail { get; } = thumbnail;

    public string FileName => Photo.FileName;

    public string DateText => Photo.CapturedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
}
