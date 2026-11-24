using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using BirdCam.UI.Imaging;
using BirdCam.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BirdCam.UI.ViewModels;

/// <summary>Справочник видов: загрузка карточки из Википедии, проверка и сохранение.</summary>
public sealed partial class SpeciesCatalogViewModel : ObservableObject
{
    private readonly ISpeciesCatalog _catalog;
    private readonly IWikipediaSpeciesLookup _wikipedia;
    private readonly StorageLayout _layout;
    private readonly IDialogService _dialogs;
    private readonly StatusService _status;
    private readonly ILogger<SpeciesCatalogViewModel> _logger;
    private readonly Task _initialRefresh;

    private Guid? _editingId;
    private byte[]? _imageBytes;
    private string? _imageExtension;
    private bool _suppressSelection;
    private bool _refreshing;

    public SpeciesCatalogViewModel(
        ISpeciesCatalog catalog,
        IWikipediaSpeciesLookup wikipedia,
        StorageLayout layout,
        IDialogService dialogs,
        StatusService status,
        ILogger<SpeciesCatalogViewModel> logger)
    {
        _catalog = catalog;
        _wikipedia = wikipedia;
        _layout = layout;
        _dialogs = dialogs;
        _status = status;
        _logger = logger;
        _initialRefresh = RefreshAsync();
    }

    public ObservableCollection<SpeciesCardItem> Species { get; } = [];

    public Task EnsureLoadedAsync() => _initialRefresh;

    [ObservableProperty]
    private SpeciesCardItem? _selectedCard;

    [ObservableProperty]
    private string _wikiInput = string.Empty;

    [ObservableProperty]
    private string _formTitle = "Новый вид";

    [ObservableProperty]
    private string _russianName = string.Empty;

    [ObservableProperty]
    private string _englishName = string.Empty;

    [ObservableProperty]
    private string _folderName = string.Empty;

    [ObservableProperty]
    private string _wikipediaUrl = string.Empty;

    [ObservableProperty]
    private string _englishWikipediaUrl = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private ImageSource? _previewImage;

    [ObservableProperty]
    private string _lookupStatus = "Вставьте ссылку на статью Википедии и нажмите «Загрузить».";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = "Справочник загружается…";

    public bool IsEditing => _editingId is not null;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            var previousId = _editingId ?? SelectedCard?.Info.Id;
            var all = await _catalog.GetAllAsync();
            Species.Clear();
            foreach (var item in all.OrderBy(item => item.RussianName, StringComparer.CurrentCultureIgnoreCase))
            {
                Species.Add(new SpeciesCardItem(item, ImageLoader.Load(_catalog.GetImagePath(item.ImageFileName))));
            }

            StatusText = Species.Count == 0
                ? "Справочник пуст. Добавьте первый вид по ссылке на Википедию."
                : $"Видов: {Species.Count}";

            var selected = Species.FirstOrDefault(item =>
                item.Info.Id == previousId || item.Info.Id == _editingId) ?? Species.FirstOrDefault();
            if (selected is null)
            {
                NewForm();
            }
            else
            {
                _suppressSelection = true;
                SelectedCard = selected;
                _suppressSelection = false;
                LoadFrom(selected.Info);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось загрузить справочник видов");
            _status.Error("Справочник: " + exception.Message);
            StatusText = exception.Message;
        }
        finally
        {
            _refreshing = false;
        }
    }

    [RelayCommand]
    private async Task LookupAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(WikiInput))
        {
            _status.Error("Вставьте ссылку на статью Википедии.");
            return;
        }

        IsBusy = true;
        LookupStatus = "Загружаю статью и фото…";
        try
        {
            var info = await _wikipedia.LookupAsync(WikiInput.Trim());
            RussianName = info.RussianName;
            EnglishName = info.EnglishName;
            FolderName = SpeciesNaming.Slugify(info.EnglishName);
            WikipediaUrl = info.WikipediaUrl;
            EnglishWikipediaUrl = info.EnglishWikipediaUrl;
            WikiInput = info.WikipediaUrl;
            Description = info.Description;
            _imageBytes = info.ImageBytes;
            _imageExtension = info.ImageExtension;
            PreviewImage = ImageLoader.LoadBytes(info.ImageBytes);
            LookupStatus = string.IsNullOrWhiteSpace(info.Description)
                ? "Данные загружены. Проверьте названия и сохраните."
                : "Данные загружены. Проверьте названия, папку и описание.";
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось загрузить вид из Википедии");
            LookupStatus = "Ошибка: " + exception.Message;
            _status.Error("Википедия: " + exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(RussianName) || string.IsNullOrWhiteSpace(EnglishName))
        {
            _status.Error("Заполните русское и английское названия.");
            return;
        }

        IsBusy = true;
        try
        {
            var draft = new SpeciesDraft
            {
                Id = _editingId,
                RussianName = RussianName,
                EnglishName = EnglishName,
                FolderName = FolderName,
                WikipediaUrl = WikipediaUrl,
                EnglishWikipediaUrl = EnglishWikipediaUrl,
                Description = Description,
                ImageBytes = _imageBytes,
                ImageExtension = _imageExtension
            };

            var saved = await _catalog.SaveAsync(draft);
            _editingId = saved.Id;
            OnPropertyChanged(nameof(IsEditing));
            _imageBytes = null;
            _imageExtension = null;
            _status.Set("Вид сохранён: " + saved.RussianName);
            await RefreshAsync();
            var selected = Species.FirstOrDefault(item => item.Info.Id == saved.Id);
            if (selected is not null)
            {
                _suppressSelection = true;
                SelectedCard = selected;
                _suppressSelection = false;
                LoadFrom(selected.Info);
            }

            StatusText = "Сохранено: " + saved.DisplayName;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось сохранить вид");
            _status.Error("Вид: " + exception.Message);
            LookupStatus = "Ошибка: " + exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void New()
    {
        _suppressSelection = true;
        SelectedCard = null;
        _suppressSelection = false;
        NewForm();
        StatusText = "Новый вид";
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_editingId is not { } id)
        {
            return;
        }

        if (!_dialogs.Confirm(
                $"Удалить вид «{RussianName}» из справочника?\n\n" +
                "Если в папке вида есть размеченные кропы, удаление будет отклонено."))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _catalog.DeleteAsync(id);
            _editingId = null;
            _status.Set("Вид удалён");
            await RefreshAsync();
            NewForm();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось удалить вид");
            _status.Error("Удаление вида: " + exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenWikipedia()
    {
        var url = string.IsNullOrWhiteSpace(WikipediaUrl) ? WikiInput : WikipediaUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            _status.Error("Ссылка на Википедию пустая или некорректная.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось открыть Википедию");
        }
    }

    [RelayCommand]
    private void OpenFolder() => _dialogs.OpenFolder(_layout.SpeciesImages);

    partial void OnSelectedCardChanged(SpeciesCardItem? value)
    {
        if (_suppressSelection || value is null)
        {
            return;
        }

        LoadFrom(value.Info);
    }

    private void LoadFrom(SpeciesInfo info)
    {
        _editingId = info.Id;
        _imageBytes = null;
        _imageExtension = null;
        RussianName = info.RussianName;
        EnglishName = info.EnglishName;
        FolderName = info.FolderName;
        WikipediaUrl = info.WikipediaUrl;
        EnglishWikipediaUrl = info.EnglishWikipediaUrl;
        WikiInput = info.WikipediaUrl;
        Description = info.Description;
        PreviewImage = ImageLoader.Load(_catalog.GetImagePath(info.ImageFileName));
        FormTitle = "Редактирование вида";
        LookupStatus = "Можно изменить поля и сохранить. Повторная загрузка из Википедии заменит данные.";
        OnPropertyChanged(nameof(IsEditing));
    }

    private void NewForm()
    {
        _editingId = null;
        _imageBytes = null;
        _imageExtension = null;
        RussianName = string.Empty;
        EnglishName = string.Empty;
        FolderName = string.Empty;
        WikipediaUrl = string.Empty;
        EnglishWikipediaUrl = string.Empty;
        WikiInput = string.Empty;
        Description = string.Empty;
        PreviewImage = null;
        FormTitle = "Новый вид";
        LookupStatus = "Вставьте ссылку на статью Википедии и нажмите «Загрузить».";
        OnPropertyChanged(nameof(IsEditing));
    }
}

/// <summary>Карточка вида в списке справочника.</summary>
public sealed class SpeciesCardItem(SpeciesInfo info, ImageSource? image)
{
    public SpeciesInfo Info { get; } = info;

    public ImageSource? Image { get; } = image;

    public string Title => Info.RussianName;

    public string Subtitle => $"{Info.EnglishName} · {Info.FolderName}";
}
