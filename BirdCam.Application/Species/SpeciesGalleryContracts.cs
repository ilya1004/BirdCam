namespace BirdCam.Application.Species;

/// <summary>Вид в галерее ручной разметки и число размеченных кропов.</summary>
public sealed record SpeciesGallerySpecies(
    string FolderName,
    string RussianName,
    string EnglishName,
    int PhotoCount)
{
    public string Display => $"{RussianName} ({PhotoCount})";

    public override string ToString() => Display;
}

/// <summary>Один вручную размеченный кроп в галерее вида.</summary>
public sealed record SpeciesGalleryPhoto(
    string FileName,
    string AbsolutePath,
    DateTimeOffset CapturedAtUtc);

/// <summary>Порядок сортировки фото в галерее.</summary>
public enum SpeciesPhotoSort
{
    Newest,
    Oldest,
    Name,
    NameDescending
}

/// <summary>Одна страница галереи и общее число фото после фильтра.</summary>
public sealed record SpeciesGalleryPage(
    IReadOnlyList<SpeciesGalleryPhoto> Photos,
    int TotalCount);
