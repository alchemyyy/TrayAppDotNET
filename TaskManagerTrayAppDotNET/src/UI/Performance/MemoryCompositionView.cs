using static TaskManagerTrayAppDotNET.UI.Performance.PerformanceText;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace TaskManagerTrayAppDotNET.UI.Performance;

/// <summary>Displays the in-use, modified, standby, and free physical-memory composition.</summary>
internal sealed class MemoryCompositionView : StackPanel
{
    private const ulong BytesPerMebibyte = 1_048_576;

    private readonly TaskManagerWindowResources _resources;
    private readonly ColumnDefinition _inUseColumn = new();
    private readonly ColumnDefinition _modifiedColumn = new();
    private readonly ColumnDefinition _standbyColumn = new();
    private readonly ColumnDefinition _freeColumn = new();
    private readonly Border _modifiedSegment;
    private readonly Border _standbySegment;
    private readonly Border _freeSegment;
    private readonly TextBlock _inUseTooltip;
    private readonly TextBlock _modifiedTooltip;
    private readonly TextBlock _standbyTooltip;
    private readonly TextBlock _freeTooltip;
    private readonly MemoryCompositionLabels _segmentLabels;
    private readonly SolidColorBrush _accentBrush;
    private readonly SolidColorBrush _inUseBrush;
    private readonly SolidColorBrush _modifiedBrush;
    private CompositeFormat? _inUseTooltipFormat;
    private CompositeFormat? _compressedTooltipFormat;
    private CompositeFormat? _modifiedTooltipFormat;
    private CompositeFormat? _standbyTooltipFormat;
    private CompositeFormat? _availableTooltipFormat;
    private CompositeFormat? _freeTooltipFormat;

    public MemoryCompositionView(
        SettingsPalette palette,
        TaskManagerWindowResources resources)
    {
        _resources = resources;
        IsVisible = false;
        Margin = resources.AxamlTaskManagerPerformance.MemoryCompositionMargin;

        TextBlock label = TrayAppDotNETSettingsUI.Text(
            text: L(nameof(AppStrings.Perf_Memory_Composition)),
            palette,
            resources.AxamlTaskManagerPerformance.DetailGraphLabelFontSize,
            (FontWeight)resources.AxamlTaskManagerPerformance.TextFontWeight);
        label.Margin = resources.AxamlTaskManagerPerformance.MemoryCompositionLabelMargin;
        Children.Add(label);

        Color accent = PerformanceDevicePresentationFactory.GetAccent(PerformanceDeviceKind.Memory);
        _accentBrush = new SolidColorBrush(accent);
        _inUseBrush = new SolidColorBrush(accent)
        {
            Opacity = resources.AxamlTaskManagerPerformance.MemoryCompositionFillOpacity
        };
        _modifiedBrush = new SolidColorBrush(accent)
        {
            Opacity = resources.AxamlTaskManagerPerformance.MemoryCompositionModifiedOpacity
        };
        _segmentLabels = new MemoryCompositionLabels(palette, resources, accent)
        {
            Margin = resources.AxamlTaskManagerPerformance.MemoryCompositionSegmentLabelsMargin
        };
        Children.Add(_segmentLabels);
        Border inUseSegment = CreateSegment(
            _inUseBrush,
            _accentBrush,
            resources.AxamlTaskManagerPerformance.MemoryCompositionSegmentBorderThickness);
        _modifiedSegment = CreateSegment(
            _modifiedBrush,
            _accentBrush,
            resources.AxamlTaskManagerPerformance.MemoryCompositionSegmentBorderThickness);
        _standbySegment = CreateSegment(
            Brushes.Transparent,
            _accentBrush,
            resources.AxamlTaskManagerPerformance.MemoryCompositionSegmentBorderThickness);
        _freeSegment = CreateSegment(
            Brushes.Transparent,
            _accentBrush,
            borderThickness: default);
        _inUseTooltip = CreateTooltip();
        _modifiedTooltip = CreateTooltip();
        _standbyTooltip = CreateTooltip();
        _freeTooltip = CreateTooltip();
        TrayAppDotNETToolTip.SetTip(inUseSegment, _inUseTooltip);
        TrayAppDotNETToolTip.SetTip(_modifiedSegment, _modifiedTooltip);
        TrayAppDotNETToolTip.SetTip(_standbySegment, _standbyTooltip);
        TrayAppDotNETToolTip.SetTip(_freeSegment, _freeTooltip);

        Grid segments = new()
        {
            ColumnDefinitions = { _inUseColumn, _modifiedColumn, _standbyColumn, _freeColumn },
            Children = { inUseSegment, _modifiedSegment, _standbySegment, _freeSegment }
        };
        Grid.SetColumn(_modifiedSegment, value: 1);
        Grid.SetColumn(_standbySegment, value: 2);
        Grid.SetColumn(_freeSegment, value: 3);

        Border frame = new()
        {
            Height = resources.AxamlTaskManagerPerformance.MemoryCompositionHeight,
            BorderBrush = _accentBrush,
            BorderThickness = resources.AxamlTaskManagerPerformance.MemoryCompositionFrameBorderThickness,
            Background = TrayAppDotNETSettingsUI.Brush(palette.Background),
            Child = segments
        };
        Children.Add(frame);
    }

    /// <summary>Draws the bar, its segments and its label ticks in shades of <paramref name="accent"/>.</summary>
    public void SetAccent(Color accent)
    {
        if (_accentBrush.Color == accent) return;

        _accentBrush.Color = accent;
        _inUseBrush.Color = accent;
        _modifiedBrush.Color = accent;
        _segmentLabels.SetTickColor(accent);
    }

    /// <summary>Updates segment widths and the segment-specific explanatory tooltips.</summary>
    public void Update(MemoryPerformanceSnapshot memory)
    {
        MemoryCompositionSnapshot composition = memory.Composition;
        ulong inUseBytes = memory.UsedPhysicalBytes;
        ulong modifiedBytes = composition.HasCompositionData ? composition.ModifiedBytes : 0;
        ulong standbyBytes = composition.HasCompositionData
            ? composition.StandbyBytes
            : memory.AvailablePhysicalBytes;
        ulong freeBytes = composition.HasCompositionData ? composition.FreeBytes : 0;
        if (memory.TotalPhysicalBytes == 0)
            inUseBytes = 1;

        _inUseColumn.Width = Star(inUseBytes);
        _modifiedColumn.Width = Star(modifiedBytes);
        _standbyColumn.Width = Star(standbyBytes);
        _freeColumn.Width = Star(freeBytes);
        _modifiedSegment.IsVisible = modifiedBytes > 0;
        _standbySegment.IsVisible = standbyBytes > 0;
        _freeSegment.IsVisible = freeBytes > 0;
        _segmentLabels.SetLabels(
            L(nameof(AppStrings.Perf_Memory_SegmentInUse)),
            L(nameof(AppStrings.Perf_Memory_SegmentModified)),
            composition.HasCompositionData
                ? L(nameof(AppStrings.Perf_Memory_SegmentStandby))
                : L(nameof(AppStrings.Perf_Memory_SegmentAvailable)),
            L(nameof(AppStrings.Perf_Memory_SegmentFree)));
        _segmentLabels.SetSegments(inUseBytes, modifiedBytes, standbyBytes, freeBytes);

        _inUseTooltip.Text = BuildInUseTooltip(memory, _inUseTooltip.Text);
        _modifiedTooltip.Text = FormatTooltip(
            ref _modifiedTooltipFormat,
            nameof(AppStrings.Perf_Memory_ModifiedTooltipFormat),
            modifiedBytes,
            _modifiedTooltip.Text);
        _standbyTooltip.Text = composition.HasCompositionData
            ? FormatTooltip(
                ref _standbyTooltipFormat,
                nameof(AppStrings.Perf_Memory_StandbyTooltipFormat),
                standbyBytes,
                _standbyTooltip.Text)
            : FormatTooltip(
                ref _availableTooltipFormat,
                nameof(AppStrings.Perf_Memory_AvailableTooltipFormat),
                standbyBytes,
                _standbyTooltip.Text);
        _freeTooltip.Text = FormatTooltip(
            ref _freeTooltipFormat,
            nameof(AppStrings.Perf_Memory_FreeTooltipFormat),
            freeBytes,
            _freeTooltip.Text);
    }

    private string BuildInUseTooltip(MemoryPerformanceSnapshot memory, string? previous)
    {
        StringBuilder builder = RentTextBuilder().AppendFormat(
            CultureInfo.CurrentCulture,
            GetFormat(ref _inUseTooltipFormat, nameof(AppStrings.Perf_Memory_InUseTooltipFormat)),
            RoundMebibytes(memory.UsedPhysicalBytes));
        MemoryCompositionSnapshot composition = memory.Composition;
        if (composition.HasCompressionData)
        {
            builder.Append("\n\n").AppendFormat(
                CultureInfo.CurrentCulture,
                GetFormat(ref _compressedTooltipFormat, nameof(AppStrings.Perf_Memory_CompressedTooltipFormat)),
                RoundMebibytes(composition.CompressedBytes),
                RoundMebibytes(composition.EstimatedDataBytes),
                RoundMebibytes(composition.SavedBytes));
        }

        return ToText(builder, previous);
    }

    /// <summary>Formats a segment tooltip around its size in mebibytes, keeping <paramref name="previous"/> while unchanged.</summary>
    private static string FormatTooltip(ref CompositeFormat? format, string key, ulong bytes, string? previous) =>
        ToText(
            RentTextBuilder().AppendFormat(CultureInfo.CurrentCulture, GetFormat(ref format, key), RoundMebibytes(bytes)),
            previous);

    private TextBlock CreateTooltip() => new()
    {
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = _resources.AxamlTaskManagerPerformance.MemoryCompositionTooltipMaximumWidth
    };

    private static Border CreateSegment(
        IBrush background,
        IBrush borderBrush,
        Thickness borderThickness) => new()
    {
        Background = background, BorderBrush = borderBrush, BorderThickness = borderThickness
    };

    private static GridLength Star(ulong value) =>
        new(value, GridUnitType.Star);

    /// <summary>Rounds a byte count to whole mebibytes, which the tooltips show as plain digits.</summary>
    private static ulong RoundMebibytes(ulong bytes)
    {
        double mebibytes = bytes / (double)BytesPerMebibyte;
        return mebibytes >= ulong.MaxValue
            ? ulong.MaxValue
            : (ulong)Math.Round(mebibytes, MidpointRounding.AwayFromZero);
    }
}
