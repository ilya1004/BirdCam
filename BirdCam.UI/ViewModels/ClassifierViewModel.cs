using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Settings;
using BirdCam.Application.Species;
using BirdCam.Application.Training;
using BirdCam.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BirdCam.UI.ViewModels;

/// <summary>Обучение второго этапа — EfficientNet-B2 — отдельно от разметки.</summary>
public sealed partial class ClassifierViewModel : ObservableObject, IDisposable
{
    private const int MaxLogLines = 2000;

    private readonly ISpeciesTrainingService _training;
    private readonly ISpeciesCatalog _catalog;
    private readonly ISettingsProvider _settings;
    private readonly IDialogService _dialogs;
    private readonly StatusService _status;
    private readonly ILogger<ClassifierViewModel> _logger;
    private readonly Queue<string> _logLines = new();
    private readonly Task _initialRefresh;
    private readonly SemaphoreSlim _exclusionSaveGate = new(1, 1);

    private CancellationTokenSource? _cts;
    private string? _lastOnnxPath;
    private DateTime? _startedAt;
    private bool _refreshing;
    private bool _loadingClasses;

    public ClassifierViewModel(
        ISpeciesTrainingService training,
        ISpeciesCatalog catalog,
        ISettingsProvider settings,
        IDialogService dialogs,
        StatusService status,
        ILogger<ClassifierViewModel> logger)
    {
        _training = training;
        _catalog = catalog;
        _settings = settings;
        _dialogs = dialogs;
        _status = status;
        _logger = logger;
        _initialRefresh = RefreshAsync();
    }

    public ObservableCollection<ClassifierClassItem> Classes { get; } = [];

    public ObservableCollection<SpeciesModelVersion> ModelVersions { get; } = [];

    public Task EnsureLoadedAsync() => _initialRefresh;

    public int ImageSize => 260;

    [ObservableProperty]
    private int _unlabeledCount;

    [ObservableProperty]
    private int _labeledCount;

    [ObservableProperty]
    private int _skippedCount;

    [ObservableProperty]
    private string _classesSummary = "Классы не размечены";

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
    private string _historySummary = "История версий пуста";

    [ObservableProperty]
    private string _historyOpenHint = "species\\models\\history.json";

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

    [ObservableProperty]
    private bool _canTrainNow;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (_refreshing || IsTraining)
        {
            return;
        }

        _refreshing = true;
        try
        {
            await ReloadAuditAsync();
            await CheckEnvironmentAsync(appendLog: false);
            await RefreshModelHistoryAsync();
            UpdateActiveModelText();
            UpdateSplitSummary();
            StatusText = IncludedClasses.Count >= 2 && IncludedClasses.All(item => item.Count >= 10)
                ? "Можно обучать классификатор."
                : "Нужно минимум 2 включённых вида и по 10 кропов на вид.";
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Не удалось загрузить классификатор видов");
            _status.Error("Классификатор: " + exception.Message);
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
    private async Task PrepareSplitAsync()
    {
        if (IsBusy || IsTraining)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var split = await _training.PrepareSplitAsync(
                Math.Clamp(ValidationPercent, 10, 40),
                ExcludedFolders);
            SplitText = split.Message;
            AppendLog("Сплит: " + split.Message);
            StatusText = "train/val готовы.";
            _status.Set("train/val классификатора готовы");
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
            if (IncludedClasses.Count < 2 || IncludedClasses.Any(item => item.Count < 10))
            {
                throw new InvalidOperationException(
                    "Нужно минимум 2 включённых вида и по 10 кропов в каждом. Сейчас: " +
                    string.Join(", ", IncludedClasses.Select(item => item.Display)));
            }

            var environment = await _training.DetectEnvironmentAsync();
            ApplyEnvironment(environment);
            if (!environment.IsReady)
            {
                throw new InvalidOperationException(environment.Message);
            }

            var excludedFolders = ExcludedFolders;
            var split = await _training.PrepareSplitAsync(
                Math.Clamp(ValidationPercent, 10, 40),
                excludedFolders);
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
                Math.Clamp(ValidationPercent, 10, 40),
                ExcludedFolders: excludedFolders);

            var progress = new Progress<TrainingProgress>(OnTrainingProgress);
            var result = await _training.TrainAsync(options, progress, _cts.Token);

            if (result.Success)
            {
                _lastOnnxPath = result.BestOnnxPath;
                HasResult = !string.IsNullOrWhiteSpace(_lastOnnxPath);
                ResultText = BuildResultText(result);
                MetricsText = FormatMetrics(result.Metrics);
                StatusText = result.BestOnnxPath is null
                    ? "Обучение завершено, ONNX не получен."
                    : "Готово. Можно установить классификатор.";
                _status.Set(result.BestOnnxPath is null
                    ? "Классификатор обучен без ONNX"
                    : "Классификатор обучен: " + Path.GetFileName(result.BestOnnxPath));
                await RefreshModelHistoryAsync();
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
    private void OpenRunsFolder()
    {
        var path = Path.Combine(_training.SpeciesDirectory, "runs");
        _dialogs.OpenFolder(Directory.Exists(path) ? path : _training.SpeciesDirectory);
    }

    [RelayCommand]
    private void ShowTrainingGuide()
    {
        _dialogs.Info(
            "Параметры обучения EfficientNet-B2\n\n" +
            "Эпохи — 30–60 обычно достаточно. Больше эпох = дольше и риск " +
            "переобучения; обучение само остановится, если macro-F1 не улучшается 8 эпох.\n\n" +
            "Batch — 16–32 для входа 260×260. Если не хватает памяти GPU, поставьте 8. " +
            "Больший batch ускоряет эпоху, но требует больше памяти.\n\n" +
            "Val, % — 15–25. В валидацию уходят последние по времени кропы, они не " +
            "участвуют в train. Меньше 10% — оценка шумная, больше 30% — мало данных " +
            "для обучения.\n\n" +
            "Устройство — 0 для GPU (ROCm/CUDA) или cpu для процессора. На GPU обычно " +
            "значительно быстрее.\n\n" +
            "Перед запуском:\n" +
            "• нужно минимум 2 включённых вида и по 10 кропов на вид;\n" +
            "• снимите галочки с видов, которые не нужны в этой версии;\n" +
            "• вход модели всегда 260×260, менять его без переобучения нельзя.\n\n" +
            "После обучения смотрите accuracy, macro-F1 и val loss. История версий " +
            "с датой и количеством видов сохранится автоматически.");
    }

    [RelayCommand]
    private void OpenModelHistory()
    {
        var path = Path.Combine(_training.SpeciesDirectory, "models", "history.json");
        if (File.Exists(path))
        {
            _dialogs.OpenFile(path);
            return;
        }

        var directory = Path.GetDirectoryName(path)!;
        _dialogs.OpenFolder(Directory.Exists(directory) ? directory : _training.SpeciesDirectory);
    }

    private async Task RefreshModelHistoryAsync()
    {
        try
        {
            var versions = await _training.GetModelVersionsAsync();
            ModelVersions.Clear();
            foreach (var version in versions.Take(20))
            {
                ModelVersions.Add(version);
            }

            HistorySummary = versions.Count == 0
                ? "Пока нет обученных версий."
                : $"Версий: {versions.Count} · последняя: {versions[0].TrainedAtText}";
            HistoryOpenHint = Path.Combine(_training.SpeciesDirectory, "models", "history.json");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось загрузить историю версий классификатора");
            HistorySummary = "История версий недоступна.";
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _exclusionSaveGate.Dispose();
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
            var display = await MapClassesAsync(result.Classes);
            ResultText = $"Установлено: {result.ModelFileName}\nКлассы: {string.Join(", ", display)}";
            UpdateActiveModelText();
            await RefreshModelHistoryAsync();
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
        var species = await _catalog.GetAllAsync();
        var audit = await _training.AuditAsync();
        UnlabeledCount = audit.Unlabeled;
        LabeledCount = audit.Labeled;
        SkippedCount = audit.Skipped;

        var excluded = new HashSet<string>(
            Classes.Count > 0
                ? ExcludedFolders
                : _settings.Current.Species?.ExcludedFolders ?? [],
            StringComparer.OrdinalIgnoreCase);

        _loadingClasses = true;
        try
        {
            Classes.Clear();
            foreach (var item in audit.Classes)
            {
                var display = DisplayName(item.Name, species);
                Classes.Add(new ClassifierClassItem(
                    item.Name,
                    display,
                    item.Count,
                    !excluded.Contains(item.Name),
                    OnClassIncludedChanged));
            }
        }
        finally
        {
            _loadingClasses = false;
        }

        ClassesSummary = BuildClassesSummary();
        UpdateCanTrainNow();
    }

    private void OnClassIncludedChanged()
    {
        if (_loadingClasses)
        {
            return;
        }

        ClassesSummary = BuildClassesSummary();
        OnPropertyChanged(nameof(IncludedClasses));
        OnPropertyChanged(nameof(ExcludedFolders));
        UpdateCanTrainNow();
        StatusText = CanTrainNow
            ? "Можно обучать классификатор."
            : "Нужно минимум 2 включённых вида и по 10 кропов на вид.";

        if (!IsTraining)
        {
            _ = SaveExcludedFoldersAsync();
        }
    }

    private string BuildClassesSummary()
    {
        var included = IncludedClasses;
        var excluded = Classes
            .Where(item => !item.IsIncluded)
            .Select(item => item.DisplayName)
            .ToList();

        var includedText = included.Count == 0
            ? "В обучении: нет видов"
            : $"В обучении: видов {included.Count} · {included.Sum(item => item.Count)} кропов";
        return excluded.Count == 0
            ? includedText
            : includedText + " · исключены: " + string.Join(", ", excluded);
    }

    private async Task SaveExcludedFoldersAsync()
    {
        await _exclusionSaveGate.WaitAsync();
        try
        {
            var current = _settings.Current.Clone();
            current.Species ??= new SpeciesSettings();
            current.Species.ExcludedFolders = ExcludedFolders.ToList();
            await _settings.SaveAsync(current);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось сохранить исключённые виды");
        }
        finally
        {
            _exclusionSaveGate.Release();
        }
    }

    public IReadOnlyList<ClassifierClassItem> IncludedClasses =>
        Classes.Where(item => item.IsIncluded).ToList();

    public IReadOnlyList<string> ExcludedFolders =>
        Classes.Where(item => !item.IsIncluded).Select(item => item.FolderName).ToList();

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

        UpdateCanTrainNow();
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

        if (progress.Phase == TrainingPhase.Completed)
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

    private void UpdateCanTrainNow()
        => CanTrainNow = !IsTraining && !IsBusy &&
                         IsEnvironmentReady &&
                         IncludedClasses.Count >= 2 &&
                         IncludedClasses.All(item => item.Count >= 10);

    private static double? Find(IReadOnlyDictionary<string, double> metrics, string key)
        => metrics.TryGetValue(key, out var value) ? value : null;

    private static string FormatMetrics(IReadOnlyDictionary<string, double>? metrics)
    {
        if (metrics is null)
        {
            return "—";
        }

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

    private async Task<IReadOnlyList<string>> MapClassesAsync(IEnumerable<string> classes)
    {
        var result = new List<string>();
        foreach (var folder in classes)
        {
            var info = await _catalog.FindByFolderAsync(folder);
            result.Add(info?.RussianName ?? folder);
        }

        return result;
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

    private static string DisplayName(string folder, IReadOnlyList<SpeciesInfo> species)
    {
        var info = species.FirstOrDefault(item =>
            string.Equals(item.FolderName, folder, StringComparison.OrdinalIgnoreCase));
        return info is null || string.IsNullOrWhiteSpace(info.RussianName)
            ? folder
            : info.RussianName;
    }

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

/// <summary>Вид в списке обучения с галочкой «участвует».</summary>
public sealed partial class ClassifierClassItem : ObservableObject
{
    private readonly Action _includedChanged;

    public ClassifierClassItem(
        string folderName,
        string displayName,
        int count,
        bool isIncluded,
        Action includedChanged)
    {
        FolderName = folderName;
        DisplayName = displayName;
        Count = count;
        _isIncluded = isIncluded;
        _includedChanged = includedChanged;
    }

    public string FolderName { get; }

    public string DisplayName { get; }

    public int Count { get; }

    public string Display => $"{DisplayName}: {Count}";

    [ObservableProperty]
    private bool _isIncluded;

    partial void OnIsIncludedChanged(bool value) => _includedChanged();
}
