using System.Reflection;
using Avalonia.Controls;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.UI;
using TaskManagerTrayAppDotNET.UI.Performance;
using static TaskManagerTrayAppDotNET.Tests.TestLocalization;
using AppStrings = TaskManagerTrayAppDotNET.Localization.Strings;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

[Collection(PerformanceDeviceCardWindowTestCollection.CollectionName)]
public sealed class MemoryCompositionViewTests
{
    private const ulong Mebibyte = 1_048_576;

    [Fact]
    public void TooltipsShowEachSegmentInWholeMebibytesAndKeepTheirStringsWhileUnchanged() =>
        AvaloniaTestHost.Run(static () =>
        {
            MemoryPerformanceSnapshot memory = MemoryPerformanceSnapshot.Empty with
            {
                HasMemoryData = true,
                TotalPhysicalBytes = 32_768 * Mebibyte,
                UsedPhysicalBytes = 12_000 * Mebibyte + Mebibyte / 2,
                AvailablePhysicalBytes = 20_000 * Mebibyte,
                Composition = new MemoryCompositionSnapshot(
                    HasCompositionData: true,
                    ModifiedBytes: 300 * Mebibyte,
                    StandbyBytes: 15_000 * Mebibyte,
                    FreeBytes: 5_000 * Mebibyte - 1,
                    HasCompressionData: true,
                    CompressedBytes: 400 * Mebibyte,
                    EstimatedDataBytes: 1_200 * Mebibyte,
                    SavedBytes: 800 * Mebibyte)
            };
            MemoryCompositionView view = new(TestPalettes.Default(), new TaskManagerWindowResources());

            view.Update(memory);
            string?[] shown = ReadTooltips(view);
            view.Update(memory with { UsedPhysicalBytes = memory.UsedPhysicalBytes + 1 });
            string?[] repeated = ReadTooltips(view);
            view.Update(memory with { Composition = memory.Composition with { HasCompositionData = false } });
            string?[] withoutComposition = ReadTooltips(view);

            Assert.Equal(
                string.Concat(
                    F(nameof(AppStrings.Perf_Memory_InUseTooltipFormat), "12001"),
                    "\n\n",
                    F(nameof(AppStrings.Perf_Memory_CompressedTooltipFormat), "400", "1200", "800")),
                shown[0]);
            Assert.Equal(F(nameof(AppStrings.Perf_Memory_ModifiedTooltipFormat), "300"), shown[1]);
            Assert.Equal(F(nameof(AppStrings.Perf_Memory_StandbyTooltipFormat), "15000"), shown[2]);
            Assert.Equal(F(nameof(AppStrings.Perf_Memory_FreeTooltipFormat), "5000"), shown[3]);
            for (int tooltipIndex = 0; tooltipIndex < shown.Length; tooltipIndex++)
                Assert.Same(shown[tooltipIndex], repeated[tooltipIndex]);
            Assert.Equal(F(nameof(AppStrings.Perf_Memory_AvailableTooltipFormat), "20000"), withoutComposition[2]);
        });

    private static string?[] ReadTooltips(MemoryCompositionView view) =>
    [
        ReadTooltip(view, "_inUseTooltip"),
        ReadTooltip(view, "_modifiedTooltip"),
        ReadTooltip(view, "_standbyTooltip"),
        ReadTooltip(view, "_freeTooltip")
    ];

    private static string? ReadTooltip(MemoryCompositionView view, string fieldName) =>
        ((TextBlock)typeof(MemoryCompositionView)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(view)!).Text;
}
