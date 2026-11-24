using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BirdCam.Application.Abstractions;
using BirdCam.Application.Settings;
using BirdCam.Application.Storage;
using BirdCam.Application.Species;
using BirdCam.Application.Training;
using BirdCam.Domain.ValueObjects;
using BirdCam.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;

namespace BirdCam.UI.Diagnostics;

/// <summary>
/// Проверка классификатора видов без UI: аудит кропов, окружение Python/timm,
/// короткое обучение EfficientNet-B2 при --species-train-smoke и установка ONNX.
/// </summary>
internal static class SpeciesCheckRunner
{
    public static async Task<int> RunAsync(
        IServiceProvider services,
        StorageLayout layout,
        AppSettings settings,
        string[] args)
    {
        var log = new StringBuilder();
        var species = services.GetRequiredService<ISpeciesTrainingService>();
        var exitCode = 0;

        void Write(string line)
        {
            log.AppendLine($"{DateTime.Now:HH:mm:ss} {line}");
            Console.WriteLine(line);
        }

        try
        {
            Write($"species: {species.SpeciesDirectory}");

            var installPath = GetOption(args, "--install");
            if (!string.IsNullOrWhiteSpace(installPath))
            {
                var installed = await species.InstallAsync(installPath);
                Write($"install: {installed.ModelFileName} -> {installed.ModelPath}");
                Write("install: classes=" + string.Join(", ", installed.Classes));
                exitCode = 0;
                Write("RESULT: SPECIES INSTALL OK");
                return exitCode;
            }

            var wikiUrl = GetOption(args, "--wiki");
            if (!string.IsNullOrWhiteSpace(wikiUrl))
            {
                var wiki = services.GetRequiredService<IWikipediaSpeciesLookup>();
                var info = await wiki.LookupAsync(wikiUrl);
                Write($"wiki: ru={info.RussianName}");
                Write($"wiki: en={info.EnglishName}");
                Write($"wiki: url={info.WikipediaUrl}");
                Write($"wiki: en-url={info.EnglishWikipediaUrl}");
                Write($"wiki: description={info.Description.Length} chars");
                Write($"wiki: image={info.ImageBytes?.Length ?? 0} bytes {info.ImageExtension}");
                Write("RESULT: WIKI OK");
                return 0;
            }

            if (args.Contains("--reset", StringComparer.OrdinalIgnoreCase))
            {
                var moved = await species.ResetAssignmentsAsync();
                Write($"reset: moved {moved} crops back to unlabeled");
                Write("RESULT: RESET OK");
                return 0;
            }

            var catalogSmokeUrl = GetOption(args, "--catalog-smoke");
            if (!string.IsNullOrWhiteSpace(catalogSmokeUrl))
            {
                var vm = services.GetRequiredService<SpeciesCatalogViewModel>();
                await vm.EnsureLoadedAsync();
                vm.WikiInput = catalogSmokeUrl;
                await vm.LookupCommand.ExecuteAsync(null);
                Write($"catalog-smoke: ru={vm.RussianName}");
                Write($"catalog-smoke: en={vm.EnglishName}");
                Write($"catalog-smoke: folder={vm.FolderName}");
                Write($"catalog-smoke: image={(vm.PreviewImage is null ? "no" : "yes")}");
                await vm.SaveCommand.ExecuteAsync(null);
                Write($"catalog-smoke: status={vm.StatusText}");

                var catalog = services.GetRequiredService<ISpeciesCatalog>();
                var saved = (await catalog.GetAllAsync())
                    .FirstOrDefault(item => string.Equals(item.RussianName, vm.RussianName, StringComparison.OrdinalIgnoreCase));
                if (saved is null)
                {
                    Write("RESULT: CATALOG SMOKE FAIL (not saved)");
                    return 3;
                }

                Write($"catalog-smoke: saved id={saved.Id}, folder={saved.FolderName}, image={saved.ImageFileName}");
                await catalog.DeleteAsync(saved.Id);
                Write("RESULT: CATALOG SMOKE OK (cleaned up)");
                return 0;
            }

            var classifyPath = GetOption(args, "--classify");
            if (!string.IsNullOrWhiteSpace(classifyPath))
            {
                return await ClassifyImageAsync(
                    classifyPath,
                    services.GetRequiredService<ISpeciesClassifier>(),
                    Write);
            }

            var detectPath = GetOption(args, "--detect-classify");
            if (!string.IsNullOrWhiteSpace(detectPath))
            {
                return await DetectAndClassifyImageAsync(
                    detectPath,
                    services.GetRequiredService<IDetector>(),
                    services.GetRequiredService<ISpeciesClassifier>(),
                    Write);
            }

            await species.ImportCropsAsync();
            var audit = await species.AuditAsync();
            var catalogService = services.GetRequiredService<ISpeciesCatalog>();
            var catalogItems = await catalogService.GetAllAsync();
            Write($"catalog: {catalogItems.Count} species");
            foreach (var item in catalogItems)
            {
                Write($"species {item.RussianName} ({item.EnglishName}) → crops/{item.FolderName}");
            }

            Write($"crops: unlabeled={audit.Unlabeled}, labeled={audit.Labeled}, skipped={audit.Skipped}, classes={audit.ClassCount}");
            foreach (var item in audit.Classes)
            {
                Write($"class {item.Name}: {item.Count}");
            }

            var environment = await species.DetectEnvironmentAsync();
            Write($"python: {(environment.IsReady ? "OK" : "FAIL")} — {environment.Message}");
            Write($"python path: {environment.PythonPath}");
            Write($"torch: {environment.TorchVersion}, timm: {environment.TimmVersion}, gpu={environment.CudaAvailable}");

            if (settings.Species is not { Enabled: true })
            {
                Write("species: classifier disabled in settings");
            }

            exitCode = audit.CanTrain && environment.IsReady ? 0 : 1;
            Write(exitCode == 0 ? "RESULT: OK" : "RESULT: NOT READY");

            if (args.Contains("--species-train-smoke", StringComparer.OrdinalIgnoreCase) && exitCode == 0)
            {
                var split = await species.PrepareSplitAsync(20);
                Write($"split: {split.Message}");
                var progress = new InlineProgress<TrainingProgress>(item =>
                    Write((item.IsLog ? "log: " : $"progress[{item.Phase}] ") + item.Message));
                var result = await species.TrainAsync(
                    new SpeciesTrainingOptions(
                        GetIntOption(args, "--epochs", 3),
                        GetIntOption(args, "--batch", 16),
                        260,
                        environment.CudaAvailable ? "0" : "cpu",
                        0,
                        20),
                    progress);
                Write($"train: success={result.Success}, canceled={result.Canceled}, error={result.Error}");
                Write($"train: onnx={result.BestOnnxPath}");
                Write($"train: run={result.RunDirectory}");
                Write($"train: log={result.LogPath}");
                exitCode = result.Success && result.BestOnnxPath is not null ? 0 : 3;
                Write(exitCode == 0 ? "RESULT: SPECIES TRAIN OK" : "RESULT: SPECIES TRAIN FAIL");
            }
        }
        catch (Exception exception)
        {
            Write("RESULT: FAIL " + exception);
            exitCode = 2;
        }
        finally
        {
            Directory.CreateDirectory(layout.Logs);
            await File.WriteAllTextAsync(Path.Combine(layout.Logs, "species-check.log"), log.ToString());
        }

        return exitCode;
    }

    private static async Task<int> ClassifyImageAsync(
        string path,
        ISpeciesClassifier classifier,
        Action<string> write)
    {
        if (!classifier.IsAvailable)
        {
            write("classify: classifier unavailable — " + classifier.Status);
            return 1;
        }

        using var mat = Cv2.ImRead(path, ImreadModes.Color);
        if (mat.Empty())
        {
            write("classify: cannot read " + path);
            return 1;
        }

        using var frame = VideoFrame.Rent(mat.Width, mat.Height, DateTimeOffset.UtcNow);
        Marshal.Copy(mat.Data, frame.Pixels, 0, mat.Width * mat.Height * 3);
        var prediction = await classifier.ClassifyAsync(frame, new BoundingBox(0, 0, 1, 1));
        if (prediction is null)
        {
            write("classify: null");
            return 1;
        }

        WritePrediction(prediction, write);
        write("RESULT: SPECIES CLASSIFY OK");
        return 0;
    }

    private static async Task<int> DetectAndClassifyImageAsync(
        string path,
        IDetector detector,
        ISpeciesClassifier classifier,
        Action<string> write)
    {
        using var mat = Cv2.ImRead(path, ImreadModes.Color);
        if (mat.Empty())
        {
            write("detect-classify: cannot read " + path);
            return 1;
        }

        using var frame = VideoFrame.Rent(mat.Width, mat.Height, DateTimeOffset.UtcNow);
        Marshal.Copy(mat.Data, frame.Pixels, 0, mat.Width * mat.Height * 3);
        var birds = await detector.DetectAsync(frame);
        write($"detect: {birds.Count} birds, detector={detector.Status}");
        foreach (var bird in birds)
        {
            var prediction = classifier.IsAvailable
                ? await classifier.ClassifyAsync(frame, bird.Box)
                : null;
            if (prediction is null)
            {
                write($"  bird {bird.Confidence:P1}, species unavailable");
                continue;
            }

            WritePrediction(prediction, write);
        }

        write("RESULT: SPECIES DETECT+CLASSIFY OK");
        return 0;
    }

    private static void WritePrediction(SpeciesPrediction prediction, Action<string> write)
    {
        write($"classify: {prediction.Label} {prediction.Confidence:P1} unknown={prediction.IsUnknown}");
        foreach (var item in prediction.TopK)
        {
            write($"  {item.Label}: {item.Confidence:P1}");
        }
    }

    private static int GetIntOption(string[] args, string name, int fallback)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[index + 1], out var value))
            {
                return value;
            }
        }

        return fallback;
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
