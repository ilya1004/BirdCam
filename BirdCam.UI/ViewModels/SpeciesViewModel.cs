using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Settings;
using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using BirdCam.Application.Training;
using BirdCam.UI.Imaging;
using BirdCam.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BirdCam.UI.ViewModels;

/// <summary>Разметка кропов по видам и обучение EfficientNet-B2.</summary>
public sealed partial class SpeciesViewModel : ObservableObject, IDisposable
{
    private const int MaxLogLines = 2000;

    private readonly ISpeciesTrainingService _training;
    private readonly ISettingsProvider _settings;
    private readonly IDialogService _dialogs;
    private readonly StatusService _status;
    private readonly ILogger<SpeciesViewModel> _logger;
    private readonly Queue<string> _logLines = new();
    private readonly Task _initialRefresh;

    private CancellationTokenSource? _cts;
    private SpeciesCrop? _currentCrop;
    private SpeciesDatasetAudit? _audit;
    private string? _lastOnnxPath;
    private DateTime? _startedAt;
    private bool _refreshing;

    public SpeciesViewModel(
        ISpeciesTrainingService training,
        ISettingsProvider settings,
        IDialogService dialogs,
        StatusService status,
        ILogger<SpeciesViewModel> logger)
    {
        _training = training;
        _settings = settings;
        _dialogs = dialogs;
        _status = status;
        _logger = logger;

        ActiveModelText = "Классификатор вида не установлен";
        _initialRefresh = RefreshAsync();
    }

    public ObservableCollection<string> ClassNames { get; } = [];

    public ObservableCollection<SpeciesClassCount> Classes { get; } = [];

    public Task EnsureLoadedAsync() => _initialRefresh;

    [ObservableProperty]
    private int _unlabeledCount;

    [ObservableProperty]
    private int _labeledCount;

    [ObservableProperty]
    private int _skippedCount;

    [ObservableProperty]
    private string _classesSummary = "Классы не созданы";

    [ObservableProperty]
    private string? _selectedClass;

    [ObservableProperty]
    private string _newClassName = string.Empty;

    [ObservableProperty]
    private string _currentCropName = "Кропов нет";

    [ObservableProperty]
    private ImageSource? _currentCropImage;

    [ObservableProperty]
    private string _remainingText = "Нет неразмеченных кропов";

    [ObservableProperty]
    private bool _hasCurrentCrop;

    [ObservableProperty]
    private bool _canTrainNow;

    [ObservableProperty]
    private string _environmentText = "Проверка Python…";

    [ObservableProperty]
    private bool _isEnvironmentReady;

    [ObservableProperty]
    private string _splitText = "train/val не подготовлены";

    [ObservableProperty]
    private string _statusText = "Проверка набора кропов…";

    [ObservableProperty]
    private string _activeModelText = "Классификатор вида не установлен";

    [ObservableProperty]
    private int _epochs = 40;

    [ObservableProperty]
    private int _batch = 16;

    [ObservableProperty]
    private int _validationPercent = 20;

    [ObservableProperty]
    private string _device = "0";

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private string _progressText = "0 / 0 эпох";

    [ObservableProperty]
    private string _metricsText = "—";

    [ObservableProperty]
    private string _logText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isTraining;

    [ObservableProperty]
    private bool _hasResult;

    [ObservableProperty]
    private string _resultText = string.Empty;

    public int ImageSize => 260;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_refreshing || IsTraining || IsBusy)
        {
            return;
        }

        _refreshing = true;
        try
        {
            await _training.ImportCropsAsync();
            await ReloadAuditAsync();
            await CheckEnvironmentAsync(appendLog: false);
            UpdateActiveModelText();
            UpdateSplitSummary();
            await LoadNextAsync();
            StatusText = _audit is { CanTrain: true }
                ? "Можно обучать классификатор."
                : "Разметьте минимум два вида, по 10 кропов на вид.";
            _logger.LogInformation(
                "Виды: классов {Classes}, размечено {Labeled}, неразмечено {Unlabeled}, canTrain={CanTrain}, canTrainNow={CanTrainNow}, env={Env}",
                _audit?.ClassCount ?? 0,
                _audit?.Labeled ?? 0,
                _audit?.Unlabeled ?? 0,
                _audit?.CanTrain ?? false,
                CanTrainNow,
                IsEnvironmentReady);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось загрузить набор кропов");
            _status.Error("Виды: " + exception.Message);
            StatusText = exception.Message;
        }
        finally
        {
            _refreshing = false;
        }
    }

    [RelayCommand]
    private async Task CheckEnvironmentAsync()
    {
        await CheckEnvironmentAsync(appendLog: true);
    }

    [RelayCommand]
    private async Task AssignAsync()
    {
        if (IsTraining || IsBusy)
        {
            return;
        }

        if (_currentCrop is null)
        {
            _status.Error("Нет кропа для разметки.");
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedClass))
        {
            _status.Error("Выберите вид.");
            return;
        }

        IsBusy = true;
        try
        {
            await _training.AssignAsync(_currentCrop.FileName, SelectedClass.Trim());
            AppendLog($"{_currentCrop.FileName} → {SelectedClass}");
            await ReloadAuditAsync();
            await LoadNextAsync();
            StatusText = "Размечено. Следующий кроп.";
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
        if (IsTraining || IsBusy || _currentCrop is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _training.SkipAsync(_currentCrop.FileName);
            AppendLog("Пропущен: " + _currentCrop.FileName);
            await ReloadAuditAsync();
            await LoadNextAsync();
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
    private async Task AddClassAsync()
    {
        var name = NewClassName?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            _status.Error("Введите название вида.");
            return;
        }

        IsBusy = true;
        try
        {
            await _training.AddClassAsync(name);
            NewClassName = string.Empty;
            await ReloadAuditAsync();
            SelectedClass = ClassNames.FirstOrDefault(item =>
                string.Equals(item, name, StringComparison.CurrentCultureIgnoreCase)) ?? name;
            AppendLog("Добавлен вид: " + name);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось добавить вид");
            _status.Error("Вид: " + exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task PrepareSplitAsync()
    {
        if (IsBusy || IsTraining)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var split = await _training.PrepareSplitAsync(Math.Clamp(ValidationPercent, 10, 40));
            SplitText = split.Message;
            AppendLog("Сплит: " + split.Message);
            StatusText = "train/val готовы.";
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось подготовить сплит видов");
            _status.Error("Сплит: " + exception.Message);
            StatusText = exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TrainAsync()
    {
        if (IsTraining)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await ReloadAuditAsync();
            if (_audit is not { CanTrain: true })
            {
                throw new InvalidOperationException(
                    "Нужно минимум 2 вида и по 10 кропов в каждом. Сейчас: " +
                    string.Join(", ", Classes.Select(item => item.Display)));
            }

            var environment = await _training.DetectEnvironmentAsync();
            ApplyEnvironment(environment);
            if (!environment.IsReady)
            {
                throw new InvalidOperationException(environment.Message);
            }

            var split = await _training.PrepareSplitAsync(Math.Clamp(ValidationPercent, 10, 40));
            SplitText = split.Message;

            _startedAt = DateTime.Now;
            _lastOnnxPath = null;
            HasResult = false;
            ResultText = string.Empty;
            ProgressValue = 0;
            ProgressText = $"0 / {Epochs} эпох";
            MetricsText = "—";
            ClearLog();
            AppendLog("Обучение EfficientNet-B2: " + split.Message);

            _cts = new CancellationTokenSource();
            IsTraining = true;
            StatusText = "Обучение классификатора…";

            var options = new SpeciesTrainingOptions(
                Math.Clamp(Epochs, 1, 300),
                Math.Clamp(Batch, 1, 64),
                ImageSize,
                string.IsNullOrWhiteSpace(Device) ? "cpu" : Device.Trim(),
                Math.Clamp(_settings.Current.Training?.Workers ?? 2, 0, 16),
                Math.Clamp(ValidationPercent, 10, 40));

            var progress = new Progress<TrainingProgress>(OnTrainingProgress);
            var result = await _training.TrainAsync(options, progress, _cts.Token);

            if (result.Success)
            {
                _lastOnnxPath = result.BestOnnxPath;
                HasResult = !string.IsNullOrWhiteSpace(_lastOnnxPath);
                ResultText = BuildResultText(result);
                StatusText = result.BestOnnxPath is null
                    ? "Обучение завершено, ONNX не получен."
                    : "Готово. Можно установить классификатор.";
                _status.Set(result.BestOnnxPath is null
                    ? "Классификатор обучен без ONNX"
                    : "Классификатор обучен: " + Path.GetFileName(result.BestOnnxPath));
            }
            else if (result.Canceled)
            {
                StatusText = "Обучение остановлено.";
                _status.Set("Обучение классификатора остановлено");
            }
            else
            {
                StatusText = "Ошибка обучения: " + (result.Error ?? "неизвестная ошибка");
                _status.Error("Классификатор: " + result.Error);
                AppendLog("ОШИБКА: " + result.Error);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Обучение остановлено.";
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Ошибка обучения классификатора");
            StatusText = exception.Message;
            _status.Error("Классификатор: " + exception.Message);
            AppendLog("Ошибка: " + exception.Message);
        }
        finally
        {
            IsTraining = false;
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
            TrainCommand.NotifyCanExecuteChanged();
            StopTrainingCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void StopTraining()
    {
        _cts?.Cancel();
        StatusText = "Останавливаю обучение…";
        AppendLog("Запрошена остановка обучения.");
    }

    [RelayCommand]
    private async Task InstallModelAsync()
    {
        if (string.IsNullOrWhiteSpace(_lastOnnxPath) || !File.Exists(_lastOnnxPath))
        {
            _status.Error("Сначала обучите классификатор.");
            return;
        }

        await InstallFromPathAsync(_lastOnnxPath);
    }

    [RelayCommand]
    private async Task InstallFromFileAsync()
    {
        var path = _dialogs.PickFile(
            "ONNX-модель (*.onnx)|*.onnx|Все файлы|*.*",
            _training.SpeciesDirectory);

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            _lastOnnxPath = path;
            await InstallFromPathAsync(path);
        }
    }

    [RelayCommand]
    private void OpenFolder() => _dialogs.OpenFolder(_training.SpeciesDirectory);

    [RelayCommand]
    private void OpenRunsFolder()
    {
        var path = Path.Combine(_training.SpeciesDirectory, "runs");
        if (Directory.Exists(path))
        {
            _dialogs.OpenFolder(path);
        }
        else
        {
            _dialogs.OpenFolder(_training.SpeciesDirectory);
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }

    private async Task InstallFromPathAsync(string path)
    {
        if (!_dialogs.Confirm(
                "Установить классификатор и включить определение видов?\n\n" +
                "После установки рамки и Telegram будут подписаны видом."))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _training.InstallAsync(path);
            _lastOnnxPath = result.ModelPath;
            HasResult = true;
            ResultText = $"Установлено: {result.ModelFileName}\nКлассы: {string.Join(", ", result.Classes)}";
            UpdateActiveModelText();
            StatusText = "Классификатор вида установлен.";
            _status.Set("Классификатор вида установлен: " + result.ModelFileName);
            _dialogs.Info(
                "Классификатор установлен и включён.\n\n" +
                "Проверьте «Настройки → Классификатор видов»: порог вида и GPU.");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось установить классификатор");
            _status.Error("Установка классификатора: " + exception.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadAuditAsync()
    {
        var audit = await _training.AuditAsync();
        _audit = audit;
        UnlabeledCount = audit.Unlabeled;
        LabeledCount = audit.Labeled;
        SkippedCount = audit.Skipped;
        RemainingText = audit.Unlabeled == 0
            ? "Нет неразмеченных кропов"
            : $"Осталось: {audit.Unlabeled}";

        Classes.Clear();
        foreach (var item in audit.Classes)
        {
            Classes.Add(item);
        }

        var previous = SelectedClass;
        ClassNames.Clear();
        foreach (var item in audit.Classes)
        {
            ClassNames.Add(item.Name);
        }

        if (ClassNames.Count == 0)
        {
            SelectedClass = null;
            ClassesSummary = "Классы не созданы";
        }
        else
        {
            SelectedClass = ClassNames.FirstOrDefault(item =>
                string.Equals(item, previous, StringComparison.CurrentCultureIgnoreCase)) ??
                ClassNames[0];
            ClassesSummary = string.Join(
                " · ",
                audit.Classes.Select(item => $"{item.Name}: {item.Count}"));
        }

        TrainCommand.NotifyCanExecuteChanged();
        UpdateCanTrainNow();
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

    private async Task CheckEnvironmentAsync(bool appendLog)
    {
        try
        {
            var environment = await _training.DetectEnvironmentAsync();
            ApplyEnvironment(environment);
            if (appendLog)
            {
                AppendLog("Окружение: " + environment.Message);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось проверить окружение классификатора");
            EnvironmentText = "Ошибка проверки: " + exception.Message;
            IsEnvironmentReady = false;
        }
    }

    private void ApplyEnvironment(TrainingEnvironment environment)
    {
        IsEnvironmentReady = environment.IsReady;
        EnvironmentText = environment.Message;
        if (string.IsNullOrWhiteSpace(Device))
        {
            Device = environment.CudaAvailable ? "0" : "cpu";
        }
        else if (!environment.CudaAvailable && string.Equals(Device, "0", StringComparison.OrdinalIgnoreCase))
        {
            Device = "cpu";
        }

        TrainCommand.NotifyCanExecuteChanged();
    }

    private void OnTrainingProgress(TrainingProgress progress)
    {
        if (progress.IsLog)
        {
            AppendLog(progress.Message);
            return;
        }

        if (!string.IsNullOrWhiteSpace(progress.Message))
        {
            StatusText = progress.Message;
            AppendLog(progress.Message);
        }

        if (progress.Epochs > 0)
        {
            ProgressText = $"{Math.Min(progress.Epoch, progress.Epochs)} / {progress.Epochs} эпох";
        }

        if (progress.Percent > 0)
        {
            ProgressValue = Math.Clamp(progress.Percent, 0, 100);
        }

        if (progress.Metrics is { Count: > 0 })
        {
            MetricsText = FormatMetrics(progress.Metrics);
        }

        if (progress.Phase == TrainingPhase.Completed && _startedAt is not null)
        {
            ProgressValue = 100;
        }
    }

    private void UpdateActiveModelText()
    {
        var species = _settings.Current.Species ?? new SpeciesSettings();
        ActiveModelText = species.Enabled && !string.IsNullOrWhiteSpace(species.ModelPath)
            ? $"Классификатор: {species.ModelPath} · порог {species.ConfidenceThreshold:P0}"
            : "Классификатор вида выключен";
    }

    private void UpdateSplitSummary()
    {
        var train = Path.Combine(_training.SpeciesDirectory, "dataset", "train");
        var val = Path.Combine(_training.SpeciesDirectory, "dataset", "val");
        var trainCount = CountImages(train);
        var valCount = CountImages(val);
        SplitText = trainCount == 0 && valCount == 0
            ? "train/val не подготовлены"
            : $"train {trainCount}, val {valCount}: файлы готовы";
    }

    private static int CountImages(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        return Directory
            .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Count(path => path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    }

    private static string FormatMetrics(IReadOnlyDictionary<string, double> metrics)
    {
        var accuracy = Find(metrics, "val_accuracy") ?? Find(metrics, "accuracy");
        var macroF1 = Find(metrics, "macro_f1");
        var loss = Find(metrics, "val_loss");
        var builder = new StringBuilder();
        if (accuracy is not null)
        {
            builder.Append($"accuracy {accuracy.Value.ToString("P1", CultureInfo.CurrentCulture)}");
        }

        if (macroF1 is not null)
        {
            if (builder.Length > 0)
            {
                builder.Append(" · ");
            }

            builder.Append($"macro-F1 {macroF1.Value.ToString("P1", CultureInfo.CurrentCulture)}");
        }

        if (loss is not null)
        {
            if (builder.Length > 0)
            {
                builder.Append(" · ");
            }

            builder.Append($"val loss {loss.Value:0.000}");
        }

        return builder.Length == 0 ? "—" : builder.ToString();
    }

    private static double? Find(IReadOnlyDictionary<string, double> metrics, string key)
        => metrics.TryGetValue(key, out var value) ? value : null;

    private static string BuildResultText(TrainingResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"ONNX: {result.BestOnnxPath ?? "—"}");
        if (result.Metrics is { Count: > 0 })
        {
            builder.AppendLine(FormatMetrics(result.Metrics));
        }

        builder.AppendLine($"Запуск: {result.RunDirectory ?? "—"}");
        builder.Append($"Журнал: {result.LogPath ?? "—"}");
        return builder.ToString();
    }

    private void AppendLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        foreach (var line in message.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            _logLines.Enqueue($"{DateTime.Now:HH:mm:ss} {line.TrimEnd()}");
            while (_logLines.Count > MaxLogLines)
            {
                _logLines.Dequeue();
            }
        }

        LogText = string.Join(Environment.NewLine, _logLines);
    }

    private void ClearLog()
    {
        _logLines.Clear();
        LogText = string.Empty;
    }

    private void UpdateCanTrainNow()
        => CanTrainNow = !IsTraining && !IsBusy && _audit is { CanTrain: true } && IsEnvironmentReady;

    partial void OnIsTrainingChanged(bool value)
    {
        UpdateCanTrainNow();
        TrainCommand.NotifyCanExecuteChanged();
        StopTrainingCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value)
    {
        UpdateCanTrainNow();
        TrainCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsEnvironmentReadyChanged(bool value)
    {
        UpdateCanTrainNow();
        TrainCommand.NotifyCanExecuteChanged();
    }
}
