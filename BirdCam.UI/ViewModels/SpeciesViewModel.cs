using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Species;
using BirdCam.UI.Imaging;
using BirdCam.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BirdCam.UI.ViewModels;

/// <summary>Разметка кропов по видам из справочника. Обучение классификатора — отдельная вкладка.</summary>
public sealed partial class SpeciesViewModel : ObservableObject
{
    private readonly ISpeciesTrainingService _training;
    private readonly ISpeciesCatalog _catalog;
    private readonly IDialogService _dialogs;
    private readonly StatusService _status;
    private readonly ILogger<SpeciesViewModel> _logger;
    private readonly Task _initialRefresh;

    private SpeciesCrop? _currentCrop;
    private SpeciesDatasetAudit? _audit;
    private bool _refreshing;

    public SpeciesViewModel(
        ISpeciesTrainingService training,
        ISpeciesCatalog catalog,
        IDialogService dialogs,
        StatusService status,
        ILogger<SpeciesViewModel> logger)
    {
        _training = training;
        _catalog = catalog;
        _dialogs = dialogs;
        _status = status;
        _logger = logger;
        _initialRefresh = RefreshAsync();
    }

    public ObservableCollection<SpeciesOption> SpeciesOptions { get; } = [];

    public ObservableCollection<SpeciesClassRow> Classes { get; } = [];

    public Task EnsureLoadedAsync() => _initialRefresh;

    [ObservableProperty]
    private SpeciesOption? _selectedSpecies;

    [ObservableProperty]
    private int _unlabeledCount;

    [ObservableProperty]
    private int _labeledCount;

    [ObservableProperty]
    private int _skippedCount;

    [ObservableProperty]
    private string _classesSummary = "Нет размеченных классов";

    [ObservableProperty]
    private string _speciesCountText = "Видов в справочнике: 0";

    [ObservableProperty]
    private string _currentCropName = "Кропов нет";

    [ObservableProperty]
    private ImageSource? _currentCropImage;

    [ObservableProperty]
    private string _remainingText = "Нет неразмеченных кропов";

    [ObservableProperty]
    private bool _hasCurrentCrop;

    [ObservableProperty]
    private bool _canAssign;

    [ObservableProperty]
    private string _statusText = "Проверка набора кропов…";

    [ObservableProperty]
    private bool _isBusy;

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
            var species = await _catalog.GetAllAsync();
            await _training.ImportCropsAsync();
            var audit = await _training.AuditAsync();
            _audit = audit;

            SyncSpeciesOptions(species, audit);
            ApplyAudit(audit, species);
            await LoadNextAsync();

            SpeciesCountText = species.Count == 0
                ? "Справочник пуст — добавьте вид на вкладке «Справочник»"
                : $"Видов в справочнике: {species.Count}";

            StatusText = species.Count == 0
                ? "Сначала добавьте вид в справочнике."
                : audit.Unlabeled == 0
                    ? "Все кропы размечены."
                    : "Выберите вид и размечайте кропы.";
            _logger.LogInformation(
                "Разметка видов: справочник {Species}, классов {Classes}, размечено {Labeled}, неразмечено {Unlabeled}",
                species.Count,
                audit.ClassCount,
                audit.Labeled,
                audit.Unlabeled);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось загрузить разметку видов");
            _status.Error("Разметка: " + exception.Message);
            StatusText = exception.Message;
        }
        finally
        {
            _refreshing = false;
        }
    }

    [RelayCommand]
    private async Task AssignAsync()
    {
        if (IsBusy || _currentCrop is null)
        {
            return;
        }

        if (SelectedSpecies is null)
        {
            _status.Error("Выберите вид из справочника.");
            return;
        }

        IsBusy = true;
        try
        {
            await _training.AssignAsync(_currentCrop.FileName, SelectedSpecies.FolderName);
            _status.Set($"Размечено: {_currentCrop.FileName} → {SelectedSpecies.RussianName}");
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось разметить кроп");
            _status.Error("Разметка: " + exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SkipAsync()
    {
        if (IsBusy || _currentCrop is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _training.SkipAsync(_currentCrop.FileName);
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось пропустить кроп");
            _status.Error("Пропуск: " + exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ResetAssignmentsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (!_dialogs.Confirm(
                "Сбросить разметку всех видов?\n\n" +
                "Все кропы вернутся в очередь «Неразмеченные», папки видов будут удалены. " +
                "Справочник видов сохранится."))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var moved = await _training.ResetAssignmentsAsync();
            _status.Set($"Разметка сброшена, кропов возвращено: {moved}");
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось сбросить разметку");
            _status.Error("Сброс разметки: " + exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenFolder() => _dialogs.OpenFolder(_training.SpeciesDirectory);

    private void ApplyAudit(SpeciesDatasetAudit audit, IReadOnlyList<SpeciesInfo> species)
    {
        UnlabeledCount = audit.Unlabeled;
        LabeledCount = audit.Labeled;
        SkippedCount = audit.Skipped;
        RemainingText = audit.Unlabeled == 0
            ? "Нет неразмеченных кропов"
            : $"Осталось: {audit.Unlabeled}";

        Classes.Clear();
        foreach (var item in audit.Classes)
        {
            var display = DisplayName(item.Name, species);
            Classes.Add(new SpeciesClassRow(item.Name, $"{display}: {item.Count}", item.Count));
        }

        ClassesSummary = audit.Classes.Count == 0
            ? "Нет размеченных классов"
            : string.Join(" · ", audit.Classes.Select(item => $"{DisplayName(item.Name, species)}: {item.Count}"));
    }

    private void SyncSpeciesOptions(
        IReadOnlyList<SpeciesInfo> species,
        SpeciesDatasetAudit audit)
    {
        var known = species
            .Select(item => new SpeciesOption(item.FolderName, item.RussianName, item.EnglishName))
            .ToList();

        // Старые папки без записи в справочнике тоже показываем, чтобы их можно было
        // переназначить, а не потерять.
        foreach (var item in audit.Classes)
        {
            if (!known.Any(option => string.Equals(option.FolderName, item.Name, StringComparison.OrdinalIgnoreCase)))
            {
                known.Add(new SpeciesOption(item.Name, item.Name, string.Empty));
            }
        }

        foreach (var existing in SpeciesOptions.ToList())
        {
            if (!known.Any(option => string.Equals(option.FolderName, existing.FolderName, StringComparison.OrdinalIgnoreCase)))
            {
                SpeciesOptions.Remove(existing);
            }
        }

        foreach (var option in known)
        {
            var current = SpeciesOptions.FirstOrDefault(item =>
                string.Equals(item.FolderName, option.FolderName, StringComparison.OrdinalIgnoreCase));
            if (current is null)
            {
                SpeciesOptions.Add(option);
            }
            else if (current != option)
            {
                var index = SpeciesOptions.IndexOf(current);
                SpeciesOptions[index] = option;
            }
        }

        var previous = SelectedSpecies?.FolderName;
        SelectedSpecies = SpeciesOptions.FirstOrDefault(option =>
            string.Equals(option.FolderName, previous, StringComparison.OrdinalIgnoreCase)) ??
            SpeciesOptions.FirstOrDefault();
    }

    private async Task LoadNextAsync()
    {
        var crops = await _training.GetUnlabeledAsync(1);
        _currentCrop = crops.FirstOrDefault();
        HasCurrentCrop = _currentCrop is not null;
        if (_currentCrop is null)
        {
            CurrentCropName = "Все кропы размечены";
            CurrentCropImage = null;
            return;
        }

        CurrentCropName = _currentCrop.FileName;
        CurrentCropImage = ImageLoader.Load(_currentCrop.AbsolutePath);
        RemainingText = $"Осталось: {Math.Max(0, UnlabeledCount - 1)}";
    }

    private static string DisplayName(string folder, IReadOnlyList<SpeciesInfo> species)
    {
        var info = species.FirstOrDefault(item =>
            string.Equals(item.FolderName, folder, StringComparison.OrdinalIgnoreCase));
        return info is null || string.IsNullOrWhiteSpace(info.RussianName)
            ? folder
            : info.RussianName;
    }

    private void UpdateCanAssign()
        => CanAssign = HasCurrentCrop && SelectedSpecies is not null && !IsBusy;

    partial void OnSelectedSpeciesChanged(SpeciesOption? value) => UpdateCanAssign();

    partial void OnHasCurrentCropChanged(bool value) => UpdateCanAssign();

    partial void OnIsBusyChanged(bool value) => UpdateCanAssign();
}
