using System.Runtime.InteropServices;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Detection;
using BirdCam.Application.Settings;
using BirdCam.Application.Storage;
using BirdCam.Domain.ValueObjects;
using BirdCam.Infrastructure.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace BirdCam.Infrastructure.Species;

/// <summary>
/// EfficientNet-B2 в ONNX: получает кроп птицы и возвращает вероятности видов.
/// Вход — NCHW 260×260, нормализация ImageNet, как при обучении.
/// </summary>
public sealed class OnnxSpeciesClassifier : ISpeciesClassifier, IDisposable
{
    private static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] Std = [0.229f, 0.224f, 0.225f];

    private readonly ISettingsProvider _settings;
    private readonly ISpeciesCatalog _catalog;
    private readonly StorageLayout _layout;
    private readonly ILogger<OnnxSpeciesClassifier> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private InferenceSession? _session;
    private string? _inputName;
    private int _inputSize = 260;
    private DenseTensor<float>? _tensor;
    private byte[]? _pixelBytes;
    private IReadOnlyDictionary<int, string> _rawClassNames = new Dictionary<int, string>();
    private IReadOnlyDictionary<int, string> _classNames = new Dictionary<int, string>();
    private string _provider = "CPU";
    private bool _disposed;

    public OnnxSpeciesClassifier(
        ISettingsProvider settings,
        ISpeciesCatalog catalog,
        StorageLayout layout,
        ILogger<OnnxSpeciesClassifier> logger)
    {
        _settings = settings;
        _catalog = catalog;
        _layout = layout;
        _logger = logger;
        _catalog.Changed += OnCatalogChanged;
    }

    public bool IsAvailable { get; private set; }

    public string Status { get; private set; } = "не инициализирован";

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(InitializeCore, cancellationToken).ConfigureAwait(false);
            await RefreshDisplayNamesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SpeciesPrediction?> ClassifyAsync(
        VideoFrame frame,
        BoundingBox box,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = _session;
            if (session is null || _inputName is null || _tensor is null || _pixelBytes is null)
            {
                return null;
            }

            return await Task.Run(() => ClassifyCore(session, frame, box), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Ошибка классификатора вида");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _catalog.Changed -= OnCatalogChanged;
        _session?.Dispose();
        _session = null;
        _gate.Dispose();
    }

    private async Task RefreshDisplayNamesAsync(CancellationToken cancellationToken)
    {
        if (_rawClassNames.Count == 0)
        {
            return;
        }

        var catalog = await _catalog.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var species in catalog)
        {
            names[species.FolderName] = species.RussianName;
            names[species.EnglishName] = species.RussianName;
            names[species.RussianName] = species.RussianName;
        }

        _classNames = _rawClassNames.ToDictionary(
            pair => pair.Key,
            pair => names.TryGetValue(pair.Value, out var display) ? display : pair.Value);
    }

    private void OnCatalogChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _ = ReloadDisplayNamesAsync();
    }

    private async Task ReloadDisplayNamesAsync()
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_disposed)
                {
                    await RefreshDisplayNamesAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Не удалось обновить названия видов классификатора");
        }
    }

    private void InitializeCore()
    {
        try
        {
            _session?.Dispose();
            _session = null;
            _tensor = null;
            _pixelBytes = null;
            _rawClassNames = new Dictionary<int, string>();
            _classNames = new Dictionary<int, string>();
            IsAvailable = false;

            var species = _settings.Current.Species ?? new SpeciesSettings();
            if (!species.Enabled)
            {
                Status = "выключен";
                return;
            }

            if (string.IsNullOrWhiteSpace(species.ModelPath))
            {
                Status = "модель не выбрана";
                return;
            }

            var path = ResolveModelPath(species.ModelPath);
            if (!File.Exists(path))
            {
                Status = $"модель не найдена: {path}";
                _logger.LogWarning("Модель классификатора вида не найдена: {Path}", path);
                return;
            }

            _session = CreateSession(path, species.UseGpu, out _provider);
            _rawClassNames = ReadClassNames(_session);
            _classNames = _rawClassNames;
            _inputName = _session.InputMetadata.Keys.First();
            var dimensions = _session.InputMetadata[_inputName].Dimensions;
            _inputSize = dimensions.Length >= 4 && dimensions[2] > 0 && dimensions[3] > 0
                ? Math.Max(dimensions[2], dimensions[3])
                : 260;

            var pixelCount = _inputSize * _inputSize;
            _tensor = new DenseTensor<float>(new[] { 1, 3, _inputSize, _inputSize });
            _pixelBytes = new byte[pixelCount * 3];

            IsAvailable = true;
            Status = $"готово: {Path.GetFileName(path)}, {_provider}, {_inputSize}px, классов {_classNames.Count}";
            _logger.LogInformation(
                "Классификатор вида загружен: {Path} ({Provider}, {Size}px, {Classes} классов)",
                path,
                _provider,
                _inputSize,
                _classNames.Count);
        }
        catch (Exception exception)
        {
            Status = "ошибка модели: " + exception.Message;
            _logger.LogError(exception, "Не удалось загрузить ONNX-классификатор вида");
        }
    }

    private SpeciesPrediction? ClassifyCore(InferenceSession session, VideoFrame frame, BoundingBox region)
    {
        using var source = OpenCvFrameConverter.ToMat(frame);
        var rect = ToRect(region.Expand(0.15), frame.Width, frame.Height);
        if (rect.Width < 8 || rect.Height < 8)
        {
            return null;
        }

        using var crop = new Mat(source, rect);
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(_inputSize, _inputSize), 0, 0, InterpolationFlags.Linear);
        Cv2.CvtColor(resized, resized, ColorConversionCodes.BGR2RGB);

        var pixelBytes = _pixelBytes!;
        Marshal.Copy(resized.Data, pixelBytes, 0, pixelBytes.Length);

        var tensor = _tensor!;
        var span = tensor.Buffer.Span;
        var pixelCount = _inputSize * _inputSize;
        for (var index = 0; index < pixelCount; index++)
        {
            var offset = index * 3;
            span[index] = (pixelBytes[offset] / 255f - Mean[0]) / Std[0];
            span[pixelCount + index] = (pixelBytes[offset + 1] / 255f - Mean[1]) / Std[1];
            span[2 * pixelCount + index] = (pixelBytes[offset + 2] / 255f - Mean[2]) / Std[2];
        }

        var inputs = new List<NamedOnnxValue>(1)
        {
            NamedOnnxValue.CreateFromTensor(_inputName!, tensor)
        };

        using var results = session.Run(inputs);
        var output = results.FirstOrDefault()?.AsTensor<float>();
        if (output is not DenseTensor<float> denseOutput)
        {
            return null;
        }

        var values = denseOutput.Buffer.Span;
        var count = denseOutput.Dimensions[^1];
        if (count <= 0)
        {
            return null;
        }

        var probabilities = new double[count];
        var max = double.MinValue;
        for (var index = 0; index < count; index++)
        {
            max = Math.Max(max, values[index]);
        }

        var sum = 0d;
        for (var index = 0; index < count; index++)
        {
            var value = Math.Exp(values[index] - max);
            probabilities[index] = value;
            sum += value;
        }

        if (sum <= 0)
        {
            return null;
        }

        var scored = new List<SpeciesScore>(count);
        for (var index = 0; index < count; index++)
        {
            var confidence = probabilities[index] / sum;
            var label = _classNames.TryGetValue(index, out var name) ? name : $"class {index}";
            scored.Add(new SpeciesScore(label, confidence));
        }

        var ordered = scored.OrderByDescending(item => item.Confidence).ToList();
        var best = ordered[0];
        var threshold = Math.Clamp(
            (_settings.Current.Species?.ConfidenceThreshold ?? 0.6),
            0.05,
            0.99);

        var unknown = best.Confidence < threshold;
        return new SpeciesPrediction(
            best.Label,
            best.Confidence,
            unknown,
            ordered.Take(5).ToList());
    }

    private static IReadOnlyDictionary<int, string> ReadClassNames(InferenceSession session)
    {
        try
        {
            if (session.ModelMetadata.CustomMetadataMap.TryGetValue("names", out var names))
            {
                return YoloLabels.ParseNames(names);
            }
        }
        catch (Exception)
        {
            // metadata необязательна
        }

        return new Dictionary<int, string>();
    }

    private InferenceSession CreateSession(string path, bool useGpu, out string provider)
    {
        provider = "CPU";

        if (useGpu)
        {
            try
            {
                using var options = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                };
                options.AppendExecutionProvider_DML(0);
                var session = new InferenceSession(path, options);
                provider = "DirectML";
                return session;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "DirectML для классификатора недоступен, переключаюсь на CPU");
            }
        }

        using var cpuOptions = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        return new InferenceSession(path, cpuOptions);
    }

    private string ResolveModelPath(string configured)
    {
        if (Path.IsPathRooted(configured))
        {
            return configured;
        }

        var target = Path.Combine(_layout.Models, configured);
        if (File.Exists(target))
        {
            return target;
        }

        var bundled = Path.Combine(AppContext.BaseDirectory, "models", configured);
        if (File.Exists(bundled))
        {
            Directory.CreateDirectory(_layout.Models);
            File.Copy(bundled, target, overwrite: false);
            return target;
        }

        return target;
    }

    private static Rect ToRect(BoundingBox region, int width, int height)
    {
        var box = region.Clamp();
        var (x, y, w, h) = box.ToPixels(width, height);

        var left = Math.Clamp((int)Math.Round(x), 0, width - 1);
        var top = Math.Clamp((int)Math.Round(y), 0, height - 1);
        var right = Math.Clamp((int)Math.Round(x + w), left + 1, width);
        var bottom = Math.Clamp((int)Math.Round(y + h), top + 1, height);

        return new Rect(left, top, right - left, bottom - top);
    }
}
