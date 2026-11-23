using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Settings;
using BirdCam.Application.Species;
using BirdCam.Application.Storage;
using BirdCam.Application.Training;
using Microsoft.Extensions.Logging;

namespace BirdCam.Infrastructure.Species;

/// <summary>Запуск обучения EfficientNet-B2 отдельным процессом Python.</summary>
public sealed class SpeciesTrainingRunner : ISpeciesTrainingRunner, IDisposable
{
    private const string MarkerPrefix = "BIRDCAM:";

    private readonly ITrainingRunner _trainingRunner;
    private readonly ISettingsProvider _settings;
    private readonly StorageLayout _layout;
    private readonly ILogger<SpeciesTrainingRunner> _logger;
    private readonly object _gate = new();

    private Process? _process;

    public SpeciesTrainingRunner(
        ITrainingRunner trainingRunner,
        ISettingsProvider settings,
        StorageLayout layout,
        ILogger<SpeciesTrainingRunner> logger)
    {
        _trainingRunner = trainingRunner;
        _settings = settings;
        _layout = layout;
        _logger = logger;
    }

    public async Task<TrainingEnvironment> DetectEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        var environment = await _trainingRunner.DetectEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        if (!environment.IsReady)
        {
            return environment;
        }

        if (string.IsNullOrWhiteSpace(environment.TimmVersion))
        {
            return environment with
            {
                IsReady = false,
                Message = environment.Message + " · timm не установлен (pip install timm scikit-learn)"
            };
        }

        return environment with
        {
            Message = environment.Message + $" · timm {environment.TimmVersion}"
        };
    }

    public async Task<TrainingResult> TrainAsync(
        SpeciesTrainingOptions options,
        IProgress<TrainingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        progress?.Report(new TrainingProgress(TrainingPhase.Setup, "Проверка Python, timm и GPU…"));
        var environment = await DetectEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        if (!environment.IsReady)
        {
            return TrainingResult.Fail(environment.Message);
        }

        var trainDirectory = Path.Combine(_layout.SpeciesDataset, "train");
        var valDirectory = Path.Combine(_layout.SpeciesDataset, "val");
        if (!Directory.Exists(trainDirectory) || !Directory.Exists(valDirectory))
        {
            return TrainingResult.Fail("Сначала подготовьте train/val на вкладке «Виды».");
        }

        Directory.CreateDirectory(_layout.SpeciesRuns);
        Directory.CreateDirectory(_layout.SpeciesLogs);

        var runName = MakeUniqueRunName();
        var runDirectory = Path.Combine(_layout.SpeciesRuns, runName);
        var logPath = Path.Combine(_layout.SpeciesLogs, runName + ".log");
        Directory.CreateDirectory(runDirectory);

        var scriptPath = Path.Combine(_layout.Species, SpeciesTrainingScript.FileName);
        if (!File.Exists(scriptPath) ||
            !string.Equals(
                await File.ReadAllTextAsync(scriptPath, cancellationToken).ConfigureAwait(false),
                SpeciesTrainingScript.Content,
                StringComparison.Ordinal))
        {
            await File.WriteAllTextAsync(
                scriptPath,
                SpeciesTrainingScript.Content,
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
        }

        var startInfo = CreateStartInfo(environment.PythonPath, scriptPath, runDirectory, options);
        await using var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        await log.WriteLineAsync($"BirdCam species training {DateTime.Now:yyyy-MM-dd HH:mm:ss}").ConfigureAwait(false);
        await log.WriteLineAsync($"Python: {environment.PythonPath} ({environment.PythonVersion})").ConfigureAwait(false);
        await log.WriteLineAsync($"torch: {environment.TorchVersion}, timm: {environment.TimmVersion}").ConfigureAwait(false);
        await log.WriteLineAsync($"command: {startInfo.FileName} {string.Join(' ', startInfo.ArgumentList)}").ConfigureAwait(false);
        await log.WriteLineAsync(new string('-', 80)).ConfigureAwait(false);

        using var process = new Process { StartInfo = startInfo };
        lock (_gate)
        {
            _process = process;
        }

        var state = new SpeciesTrainingState(options.Epochs);
        try
        {
            if (!process.Start())
            {
                return TrainingResult.Fail("Не удалось запустить Python.", logPath);
            }

            progress?.Report(new TrainingProgress(
                TrainingPhase.Setup,
                $"Python {environment.PythonVersion}, torch {environment.TorchVersion}, timm {environment.TimmVersion}. Запуск…"));

            var stdout = PumpAsync(process.StandardOutput, state, progress, log, cancellationToken);
            var stderr = PumpAsync(process.StandardError, state, progress, log, cancellationToken);

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                await log.WriteLineAsync("Отменено пользователем.").ConfigureAwait(false);
                progress?.Report(new TrainingProgress(TrainingPhase.Canceled, "Обучение остановлено."));
                return TrainingResult.Cancelled(logPath);
            }

            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            await log.WriteLineAsync($"exit code: {process.ExitCode}").ConfigureAwait(false);

            if (state.Error is not null)
            {
                progress?.Report(new TrainingProgress(TrainingPhase.Failed, state.Error));
                return TrainingResult.Fail(state.Error, logPath);
            }

            if (process.ExitCode != 0)
            {
                var error = $"Python завершился с кодом {process.ExitCode}.";
                progress?.Report(new TrainingProgress(TrainingPhase.Failed, error));
                return TrainingResult.Fail(error, logPath);
            }

            if (string.IsNullOrWhiteSpace(state.BestWeightsPath) || !File.Exists(state.BestWeightsPath))
            {
                var error = "Обучение завершилось, но best.pt не найден.";
                progress?.Report(new TrainingProgress(TrainingPhase.Failed, error));
                return TrainingResult.Fail(error, logPath);
            }

            if (!string.IsNullOrWhiteSpace(state.BestOnnxPath) && !File.Exists(state.BestOnnxPath))
            {
                state.BestOnnxPath = null;
            }

            var message = state.BestOnnxPath is null
                ? "Обучение завершено, ONNX не получен."
                : $"Готово: {Path.GetFileName(state.BestOnnxPath)}";
            progress?.Report(new TrainingProgress(
                TrainingPhase.Completed,
                message,
                state.Epoch,
                options.Epochs,
                100,
                state.MetricsSnapshot()));

            _logger.LogInformation(
                "Классификатор вида обучен: {Run}, onnx: {Onnx}",
                runDirectory,
                state.BestOnnxPath ?? "-");

            return new TrainingResult(
                true,
                false,
                state.RunDirectory ?? runDirectory,
                state.BestWeightsPath,
                state.BestOnnxPath,
                logPath,
                null,
                state.MetricsSnapshot());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Ошибка обучения классификатора");
            return TrainingResult.Fail("Ошибка обучения: " + exception.Message, logPath);
        }
        finally
        {
            lock (_gate)
            {
                _process = null;
            }
        }
    }

    public Task<string> InstallModelAsync(
        string onnxPath,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(onnxPath);
        if (!File.Exists(onnxPath))
        {
            throw new FileNotFoundException("ONNX-модель не найдена.", onnxPath);
        }

        Directory.CreateDirectory(_layout.Models);
        var target = Path.Combine(_layout.Models, Path.GetFileName(fileName));
        File.Copy(onnxPath, target, overwrite: true);
        return Task.FromResult(target);
    }

    public void Dispose()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }

        if (process is not null)
        {
            Kill(process);
        }
    }

    private async Task PumpAsync(
        StreamReader reader,
        SpeciesTrainingState state,
        IProgress<TrainingProgress>? progress,
        StreamWriter log,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                lock (state.LogGate)
                {
                    log.WriteLine(line);
                    HandleLine(line, state, progress);
                }            }
        }
        catch (OperationCanceledException)
        {
            // процесс остановлен
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Ошибка чтения вывода Python");
        }
    }

    private void HandleLine(string line, SpeciesTrainingState state, IProgress<TrainingProgress>? progress)
    {
        if (line.StartsWith(MarkerPrefix, StringComparison.Ordinal))
        {
            try
            {
                using var document = JsonDocument.Parse(line[MarkerPrefix.Length..]);
                HandleMarker(document.RootElement, state, progress);
                return;
            }
            catch (JsonException exception)
            {
                _logger.LogDebug(exception, "Некорректная строка прогресса: {Line}", line);
            }
        }

        progress?.Report(new TrainingProgress(
            state.Phase,
            line,
            state.Epoch,
            state.TotalEpochs,
            state.Percent,
            IsLog: true));
    }

    private void HandleMarker(
        JsonElement root,
        SpeciesTrainingState state,
        IProgress<TrainingProgress>? progress)
    {
        var kind = root.TryGetProperty("kind", out var kindElement) ? kindElement.GetString() : null;
        switch (kind)
        {
            case "start":
            {
                var total = GetInt(root, "epochs", state.TotalEpochs);
                var train = GetInt(root, "train", 0);
                var val = GetInt(root, "val", 0);
                state.TotalEpochs = total;
                state.Phase = TrainingPhase.Training;
                progress?.Report(new TrainingProgress(
                    TrainingPhase.Training,
                    $"Обучение: train {train}, val {val}, {total} эпох",
                    0,
                    total,
                    0));
                break;
            }
            case "epoch":
            {
                state.Epoch = GetInt(root, "epoch", state.Epoch);
                state.TotalEpochs = GetInt(root, "epochs", state.TotalEpochs);
                state.Percent = state.TotalEpochs > 0 ? state.Epoch * 100d / state.TotalEpochs : 0;
                state.SetMetrics(root);
                progress?.Report(new TrainingProgress(
                    TrainingPhase.Training,
                    $"Эпоха {state.Epoch}/{state.TotalEpochs}: train loss {GetDouble(root, "train_loss") ?? 0:0.000}, " +
                    $"val acc {GetDouble(root, "val_accuracy") ?? 0:P0}, macro-F1 {GetDouble(root, "macro_f1") ?? 0:P0}",
                    state.Epoch,
                    state.TotalEpochs,
                    state.Percent,
                    state.MetricsSnapshot()));
                break;
            }
            case "early_stop":
                progress?.Report(new TrainingProgress(
                    TrainingPhase.Training,
                    $"Ранняя остановка на эпохе {state.Epoch}, лучшая эпоха {GetInt(root, "best_epoch", 0)}",
                    state.Epoch,
                    state.TotalEpochs,
                    state.Percent,
                    state.MetricsSnapshot()));
                break;
            case "trained":
                state.BestWeightsPath = GetString(root, "best");
                state.RunDirectory = GetString(root, "run") ?? state.RunDirectory;
                state.SetMetrics(root);
                progress?.Report(new TrainingProgress(
                    TrainingPhase.Exporting,
                    "Обучение завершено, экспорт в ONNX…",
                    state.Epoch,
                    state.TotalEpochs,
                    100,
                    state.MetricsSnapshot()));
                break;
            case "phase":
                if (string.Equals(GetString(root, "phase"), "exporting", StringComparison.OrdinalIgnoreCase))
                {
                    state.Phase = TrainingPhase.Exporting;
                    progress?.Report(new TrainingProgress(
                        TrainingPhase.Exporting,
                        GetString(root, "message") ?? "Экспорт в ONNX…",
                        state.Epoch,
                        state.TotalEpochs,
                        100,
                        state.MetricsSnapshot()));
                }

                break;
            case "exported":
                state.BestOnnxPath = GetString(root, "onnx");
                state.BestWeightsPath = GetString(root, "best") ?? state.BestWeightsPath;
                break;
            case "done":
                state.BestWeightsPath = GetString(root, "best") ?? state.BestWeightsPath;
                state.BestOnnxPath = GetString(root, "onnx") ?? state.BestOnnxPath;
                state.RunDirectory = GetString(root, "output") ?? state.RunDirectory;
                state.SetMetrics(root);
                break;
            case "error":
                var message = GetString(root, "message") ?? "Неизвестная ошибка обучения.";
                var traceback = GetString(root, "traceback");
                state.Error = traceback is null ? message : message + Environment.NewLine + traceback;
                state.Phase = TrainingPhase.Failed;
                break;
        }
    }

    private ProcessStartInfo CreateStartInfo(
        string pythonPath,
        string scriptPath,
        string runDirectory,
        SpeciesTrainingOptions options)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = pythonPath,
            WorkingDirectory = _layout.Species,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add("--data");
        startInfo.ArgumentList.Add(_layout.SpeciesDataset);
        startInfo.ArgumentList.Add("--output");
        startInfo.ArgumentList.Add(runDirectory);
        startInfo.ArgumentList.Add("--epochs");
        startInfo.ArgumentList.Add(options.Epochs.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--batch");
        startInfo.ArgumentList.Add(options.Batch.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--imgsz");
        startInfo.ArgumentList.Add(options.ImageSize.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--device");
        startInfo.ArgumentList.Add(string.IsNullOrWhiteSpace(options.Device) ? "cpu" : options.Device.Trim());
        startInfo.ArgumentList.Add("--workers");
        startInfo.ArgumentList.Add(Math.Max(0, options.Workers).ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--lr");
        startInfo.ArgumentList.Add(options.LearningRate.ToString(CultureInfo.InvariantCulture));

        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["MPLBACKEND"] = "Agg";
        startInfo.Environment["TQDM_DISABLE"] = "1";
        startInfo.Environment["HF_HUB_DISABLE_PROGRESS_BARS"] = "1";
        return startInfo;
    }

    private string MakeUniqueRunName()
    {
        var baseName = "species-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = baseName;
        var suffix = 2;
        while (Directory.Exists(Path.Combine(_layout.SpeciesRuns, name)))
        {
            name = $"{baseName}-{suffix++}";
        }

        return name;
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // процесс уже завершился
        }
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        return null;
    }

    private static int GetInt(JsonElement element, string name, int fallback)
        => element.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : fallback;

    private static double? GetDouble(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.TryGetDouble(out var result) ? result : null;

    private sealed class SpeciesTrainingState(int totalEpochs)
    {
        private readonly Dictionary<string, double> _metrics = new(StringComparer.OrdinalIgnoreCase);

        public object LogGate { get; } = new();

        public TrainingPhase Phase { get; set; } = TrainingPhase.Training;

        public int Epoch { get; set; }

        public int TotalEpochs { get; set; } = Math.Max(1, totalEpochs);

        public double Percent { get; set; }

        public string? BestWeightsPath { get; set; }

        public string? BestOnnxPath { get; set; }

        public string? RunDirectory { get; set; }

        public string? Error { get; set; }

        public void SetMetrics(JsonElement root)
        {
            if (root.TryGetProperty("train_loss", out var trainLoss) && trainLoss.TryGetDouble(out var tl))
            {
                _metrics["train_loss"] = tl;
            }

            if (root.TryGetProperty("val_loss", out var valLoss) && valLoss.TryGetDouble(out var vl))
            {
                _metrics["val_loss"] = vl;
            }

            if (root.TryGetProperty("val_accuracy", out var valAcc) && valAcc.TryGetDouble(out var va))
            {
                _metrics["val_accuracy"] = va;
            }

            if (root.TryGetProperty("macro_f1", out var macroF1) && macroF1.TryGetDouble(out var mf))
            {
                _metrics["macro_f1"] = mf;
            }

            if (root.TryGetProperty("accuracy", out var accuracy) && accuracy.TryGetDouble(out var ac))
            {
                _metrics["accuracy"] = ac;
            }

            if (root.TryGetProperty("best_epoch", out var bestEpoch) && bestEpoch.TryGetInt32(out var be))
            {
                _metrics["best_epoch"] = be;
            }
        }

        public IReadOnlyDictionary<string, double> MetricsSnapshot()
            => new Dictionary<string, double>(_metrics, StringComparer.OrdinalIgnoreCase);
    }
}
