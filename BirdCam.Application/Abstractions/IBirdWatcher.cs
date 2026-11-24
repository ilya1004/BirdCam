using BirdCam.Domain.Entities;
using BirdCam.Domain.ValueObjects;

namespace BirdCam.Application.Abstractions;

public sealed record BirdObservation(
    DateTimeOffset Timestamp,
    IReadOnlyList<DetectedBird> Birds,
    string? ImagePath,
    DatasetSample? Sample);

public sealed record BirdDetections(
    DateTimeOffset Timestamp,
    IReadOnlyList<DetectedBird> Birds);

/// <summary>Фоновый наблюдатель: периодически проверяет кадры моделью и сохраняет находки.</summary>
public interface IBirdWatcher : IAsyncDisposable
{
    bool IsRunning { get; }

    string Status { get; }

    /// <summary>Событие сохранения птицы (датасет/Telegram), не чаще cooldown.</summary>
    event EventHandler<BirdObservation>? BirdObserved;

    /// <summary>Живые детекции для рамок поверх видео, без сохранения.</summary>
    event EventHandler<BirdDetections>? DetectionsUpdated;

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync();
}
