using System.Globalization;
using TaskManagerTrayAppDotNET.Models;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

public sealed class TaskManagerUsageFormatterTests
{
    private const double BytesPerMebibyte = 1_048_576;
    private const double BytesPerMegabit = 1_000_000.0 / 8;

    public static TheoryData<string> Cultures => ["", "en-US", "de-DE", "fr-FR", "ar-SA"];

    private static readonly double[] Values = [0, 0.04, 0.05, 1.25, 12.5, 99.95, 1_234.5, 98_765_432.1, 1e300];

    [Theory]
    [MemberData(nameof(Cultures))]
    public void FormatsTheSameTextAsNumberToStringWithSuffix(string cultureName)
    {
        CultureInfo culture = CultureInfo.GetCultureInfo(cultureName);
        foreach (double value in Values)
        {
            Assert.Equal(
                string.Concat(value.ToString(format: "0.#", culture), str1: "%"),
                TaskManagerUsageFormatter.FormatCPUPercent(value, culture));
            Assert.Equal(
                string.Concat((value / BytesPerMebibyte).ToString(format: "0.#", culture), str1: " MB"),
                TaskManagerUsageFormatter.FormatAppHistoryNetwork(value, culture));
            Assert.Equal(
                string.Concat((value / BytesPerMebibyte).ToString(format: "0.#", culture), str1: " MB/s"),
                TaskManagerUsageFormatter.FormatDiskRate(isAvailable: true, value, culture));
            Assert.Equal(
                string.Concat((value / BytesPerMegabit).ToString(format: "0.#", culture), str1: " Mbps"),
                TaskManagerUsageFormatter.FormatNetworkRate(isAvailable: true, value, culture));
        }

        long[] memoryValues = [0, 1, 1_048_576, 123_456_789, long.MaxValue];
        foreach (long bytes in memoryValues)
        {
            Assert.Equal(
                string.Concat((bytes / BytesPerMebibyte).ToString(format: "N1", culture), str1: " MB"),
                TaskManagerUsageFormatter.FormatMemory(bytes, culture));
        }
    }

    [Fact]
    public void ReturnsThePreviousStringWhileTheTextIsUnchanged()
    {
        CultureInfo culture = CultureInfo.InvariantCulture;
        string percent = TaskManagerUsageFormatter.FormatCPUPercent(percent: 12.5, culture);
        string memory = TaskManagerUsageFormatter.FormatMemory(2 * 1_048_576, culture);

        Assert.Same(percent, TaskManagerUsageFormatter.FormatCPUPercent(percent: 12.5, culture, percent));
        // Values that round to the same text keep the previous string as well
        Assert.Same(percent, TaskManagerUsageFormatter.FormatCPUPercent(percent: 12.51, culture, percent));
        Assert.Same(memory, TaskManagerUsageFormatter.FormatMemory(2 * 1_048_576 + 1, culture, memory));

        string changed = TaskManagerUsageFormatter.FormatCPUPercent(percent: 13, culture, percent);
        Assert.Equal(expected: "13%", changed);
        Assert.NotSame(percent, changed);
    }

    [Fact]
    public void UnavailableValuesIgnoreThePreviousString()
    {
        string unavailable = TestLocalization.L(nameof(TrayAppDotNETCommon.Localization.CommonStrings.Common_Unavailable));

        Assert.Equal(
            unavailable,
            TaskManagerUsageFormatter.FormatDiskRate(
                isAvailable: false,
                bytesPerSecond: 0,
                CultureInfo.InvariantCulture,
                previous: "0 MB/s"));
        Assert.Equal(
            unavailable,
            TaskManagerUsageFormatter.FormatCPUPercent(double.NaN, CultureInfo.InvariantCulture, previous: "0%"));
    }
}
