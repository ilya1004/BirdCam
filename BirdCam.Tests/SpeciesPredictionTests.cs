using BirdCam.Application.Species;
using BirdCam.Domain.ValueObjects;

namespace BirdCam.Tests;

public sealed class SpeciesPredictionTests
{
    [Fact]
    public void DetectedBird_ShowsSpecies_WhenKnown()
    {
        var bird = new DetectedBird("птица", 0.7, new BoundingBox(0.1, 0.1, 0.2, 0.2))
        {
            Species = new SpeciesPrediction(
                "синица",
                0.91,
                false,
                [new SpeciesScore("синица", 0.91), new SpeciesScore("лазоревка", 0.09)])
        };

        Assert.Equal("синица", bird.DisplayLabel);
        Assert.Equal(0.91, bird.DisplayConfidence, 3);
    }

    [Fact]
    public void SpeciesOption_ToString_IsHumanReadable()
    {
        var option = new SpeciesOption("great_tit", "Синица", "Great tit");

        Assert.Equal("Синица (Great tit)", option.ToString());
    }

    [Fact]
    public void DetectedBird_LocalizesCocoBirdLabel()
    {
        var bird = new DetectedBird("bird", 0.7, new BoundingBox(0.1, 0.1, 0.2, 0.2));

        Assert.Equal("птица", bird.DisplayLabel);
    }

    [Fact]
    public void DetectedBird_FallsBack_WhenSpeciesUnknown()
    {
        var bird = new DetectedBird("птица", 0.7, new BoundingBox(0.1, 0.1, 0.2, 0.2))
        {
            Species = SpeciesPrediction.Unknown(
                "синица",
                0.42,
                [new SpeciesScore("синица", 0.42), new SpeciesScore("лазоревка", 0.31)])
        };

        Assert.Equal("птица", bird.DisplayLabel);
        Assert.Equal(0.7, bird.DisplayConfidence, 3);
        Assert.Equal("вид не определён", bird.Species.DisplayLabel);
    }
}
