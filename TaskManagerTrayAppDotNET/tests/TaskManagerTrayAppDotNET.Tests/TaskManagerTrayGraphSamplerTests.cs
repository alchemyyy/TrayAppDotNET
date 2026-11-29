using TaskManagerTrayAppDotNET.UI.Tray;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class TaskManagerTrayGraphSamplerTests
{
    [Fact]
    public void DefaultPolynomialPlacementWidthsGrowTowardNewestSample()
    {
        double[] timeFractions = new double[16];
        for (int sampleIndex = 0; sampleIndex < timeFractions.Length; sampleIndex++)
            timeFractions[sampleIndex] = sampleIndex / 15.0;

        double[] samplePositions = new double[timeFractions.Length];
        TaskManagerTrayGraphSampler.CreateSamplePositions(timeFractions, samplePositions);

        Assert.Equal(expected: 0, samplePositions[0]);
        Assert.Equal(expected: 1, samplePositions[^1]);
        double previousWidth = 0;
        for (int sampleIndex = 0; sampleIndex < samplePositions.Length - 1; sampleIndex++)
        {
            double width = samplePositions[sampleIndex + 1] - samplePositions[sampleIndex];
            Assert.True(width > previousWidth);
            previousWidth = width;
        }

        Assert.True(previousWidth > 0.12);
    }

    [Fact]
    public void SpecifiedPlacementFunctionReceivesEachTimeFraction()
    {
        List<double> arguments = [];
        MarqueeSamplePlacementFunction placementFunction = Placement;

        double[] samplePositions = new double[4];
        TaskManagerTrayGraphSampler.CreateSamplePositions(
            [0, 0.5, 0.75, 1],
            samplePositions,
            placementFunction);

        Assert.Equal([0, 0.5, 0.75, 1], samplePositions);
        Assert.Equal([0, 0.5, 0.75, 1], arguments);
        return;

        double Placement(double timeFraction)
        {
            arguments.Add(timeFraction);
            return timeFraction;
        }
    }
}
