using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using TrayAppDotNETCommon.UI.Models;
using TrayAppDotNETCommon.Visuals;

namespace TrayAppDotNETCommon.UI.Controls;

internal static class FlyoutSliderLayout
{
    // Range and step defaults decide what a gesture does, so they are behavior constants rather than AXAML resources
    public const double DefaultMaximum = 100;
    public const double WheelStep = 1;
    public const double KeyboardStep = 1;
    public const double LargeKeyboardStep = 10;

    private static FlyoutSliderResources AXAMLResources => FlyoutSliderResources.Current;

    public static double TrackHeight => AXAMLResources.AxamlFlyoutSlider.TrackHeight;
    public static CornerRadius CapsuleCornerRadius => AXAMLResources.AxamlFlyoutSlider.CapsuleCornerRadius;
    public static double SecondaryOpacity => AXAMLResources.AxamlFlyoutSlider.SecondaryOpacity;
    public static double TickHeight => AXAMLResources.AxamlFlyoutSlider.TickHeight;
    public static double TickGap => AXAMLResources.AxamlFlyoutSlider.TickGap;
    public static double TickThickness => AXAMLResources.AxamlFlyoutSlider.TickThickness;
    public static double TickOpacity => AXAMLResources.AxamlFlyoutSlider.TickOpacity;
    public static double ThumbOpacity => AXAMLResources.AxamlFlyoutSlider.ThumbOpacity;
    public static double PreviewOpacity => AXAMLResources.AxamlFlyoutSlider.PreviewOpacity;
    public static double IndicatorOpacity => AXAMLResources.AxamlFlyoutSlider.IndicatorOpacity;
    public static double IndicatorWidth => AXAMLResources.AxamlFlyoutSlider.IndicatorWidth;
    public static double IndicatorFontSize => AXAMLResources.AxamlFlyoutSlider.IndicatorFontSize;
    public static double DefaultThumbWidth => AXAMLResources.AxamlFlyoutSlider.DefaultThumbWidth;
    public static double DefaultThumbHeight => AXAMLResources.AxamlFlyoutSlider.DefaultThumbHeight;
    public static double DefaultMeasureWidth => AXAMLResources.AxamlFlyoutSlider.DefaultMeasureWidth;
}

public readonly record struct FlyoutSliderPeakValues(float Min, float Max)
{
    public static readonly FlyoutSliderPeakValues Zero = new(Min: 0f, Max: 0f);
}

public sealed class FlyoutSlider : Control, IDisposable
{
    private const int MaxCachedBrushes = 32;

    private readonly Dictionary<Color, ImmutableSolidColorBrush> _brushes = [];
    private ImmutablePen? _tickPen;
    private Color _tickPenColor;
    private WheelStepAccumulator _wheelSteps;
    private int _userAdjustmentDepth;
    private bool _dragging;
    private bool _disposed;
    private IPointer? _capturedPointer;
    private double _minimum;
    private double _maximum = FlyoutSliderLayout.DefaultMaximum;
    private double _value;

    public FlyoutSlider()
    {
        Focusable = true;
        Cursor = TrayAppDotNETCursors.Hand;
    }

    public event EventHandler<double>? ValueChanged;
    public event EventHandler? UserAdjustmentStarted;
    public event EventHandler? UserAdjustmentCompleted;
    public event EventHandler? DragStarted;
    public event EventHandler? DragCompleted;

    public double Minimum
    {
        get => _minimum;
        set
        {
            if (Math.Abs(_minimum - value) < 0.001) return;
            _minimum = value;
            if (_maximum < _minimum) _maximum = _minimum;
            Value = _value;
            InvalidateVisual();
        }
    }

    public double Maximum
    {
        get => _maximum;
        set
        {
            double next = Math.Max(_minimum, value);
            if (Math.Abs(_maximum - next) < 0.001) return;
            _maximum = next;
            Value = _value;
            InvalidateVisual();
        }
    }

    public double Value
    {
        get => _value;
        set
        {
            double next = ClampValue(value);
            if (Math.Abs(_value - next) < 0.001) return;
            _value = next;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Optional value the fill grows from, toward the value on either side, instead of from <see cref="Minimum"/>.
    /// Applies only strictly inside the range; below it the track and fill use <see cref="BelowOriginTrackColor"/>
    /// and <see cref="BelowOriginProgressColor"/>.
    /// </summary>
    public double? Origin
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Optional share of the track, 0..1, that the range below <see cref="Origin"/> takes. Value and position then
    /// map linearly on each side of the origin; without it the whole range maps linearly.
    /// </summary>
    public double? OriginFraction
    {
        get;
        set
        {
            double? next = value is { } fraction && double.IsFinite(fraction)
                ? Math.Clamp(fraction, min: 0.05, max: 0.95)
                : null;
            if (field == next) return;
            field = next;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Whether a wheel notch, arrow or page key, or <see cref="AdjustByUser"/> step that would cross
    /// <see cref="Origin"/> stops on it, and Home goes to the origin before <see cref="Minimum"/>. Drags pass freely.
    /// </summary>
    public bool StopAtOrigin { get; set; }

    /// <summary>
    /// Optional lowest value the user can set, above <see cref="Minimum"/>. The range below it keeps its place on the
    /// track, drawn faded, so sliders with different limits stay aligned.
    /// </summary>
    public double? LowerLimit
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Value = _value;
            InvalidateVisual();
        }
    }

    public Color? BelowOriginTrackColor
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    public Color? BelowOriginProgressColor
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    public FlyoutSliderPeakValues PeakValues
    {
        get;
        set
        {
            if (field.Equals(value)) return;
            field = value;
            InvalidateVisual();
        }
    }

    /// <summary>Optional tick positions. Replace the collection to update the ticks.</summary>
    public IReadOnlyList<double>? TickValues
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public Color TickColor
    {
        get;
        set => SetColor(ref field, value);
    }

    public double? ProgressValueOverride
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    public Color? ProgressOverrideColor
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    public double? SecondaryValue
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    public SliderThumbGlyphOption? SecondaryThumb
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public Color? SecondaryProgressColor
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    public double SecondaryOpacity
    {
        get;
        set => SetUnitInterval(ref field, value);
    } = FlyoutSliderLayout.SecondaryOpacity;

    public double? PreviewValue
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    public double? IndicatorValue
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
        }
    }

    public Color TrackColor
    {
        get;
        set => SetColor(ref field, value);
    }

    public Color ProgressColor
    {
        get;
        set => SetColor(ref field, value);
    }

    public Color ThumbColor
    {
        get;
        set => SetColor(ref field, value);
    }

    public Color MeterPeakColor
    {
        get;
        set => SetColor(ref field, value);
    }

    public Color MeterPeakStereoColor
    {
        get;
        set => SetColor(ref field, value);
    }

    public Color IndicatorColor
    {
        get;
        set => SetColor(ref field, value);
    }

    public double WheelStep
    {
        get;
        set => field = Math.Max(val1: 0, value);
    } = FlyoutSliderLayout.WheelStep;

    public double? CoarseWheelStep
    {
        get;
        set => field = value.HasValue ? Math.Max(val1: 0, value.Value) : null;
    }

    public double KeyboardStep
    {
        get;
        set => field = Math.Max(val1: 0, value);
    } = FlyoutSliderLayout.KeyboardStep;

    public double LargeKeyboardStep
    {
        get;
        set => field = Math.Max(val1: 0, value);
    } = FlyoutSliderLayout.LargeKeyboardStep;

    public double HitTestVerticalPadding
    {
        get;
        set
        {
            double next = Math.Max(val1: 0, value);
            if (Math.Abs(field - next) < 0.001) return;
            field = next;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public double ThumbOpacity
    {
        get;
        set => SetUnitInterval(ref field, value);
    } = FlyoutSliderLayout.ThumbOpacity;

    public double PreviewOpacity
    {
        get;
        set => SetUnitInterval(ref field, value);
    } = FlyoutSliderLayout.PreviewOpacity;

    public double IndicatorOpacity
    {
        get;
        set => SetUnitInterval(ref field, value);
    } = FlyoutSliderLayout.IndicatorOpacity;

    public double IndicatorWidth
    {
        get;
        set
        {
            double next = Math.Max(val1: 1, value);
            if (Math.Abs(field - next) < 0.001) return;
            field = next;
            InvalidateVisual();
        }
    } = FlyoutSliderLayout.IndicatorWidth;

    public double IndicatorFontSize
    {
        get;
        set
        {
            double next = Math.Max(val1: 1, value);
            if (Math.Abs(field - next) < 0.001) return;
            field = next;
            InvalidateVisual();
        }
    } = FlyoutSliderLayout.IndicatorFontSize;

    [AllowNull]
    public string IndicatorGlyph
    {
        get;
        set
        {
            string next = value ?? string.Empty;
            if (field == next) return;
            field = next;
            InvalidateVisual();
        }
    } = GlyphCatalog.SLIDER_THUMB_DIAMOND.Text;

    [AllowNull]
    public string IndicatorFontFamily
    {
        get;
        set
        {
            string next = value ?? string.Empty;
            if (field == next) return;
            field = next;
            InvalidateVisual();
        }
    } = TADNFontResolver.SegoeMDL2AssetsFamilyName;

    public SliderThumbGlyphOption Thumb
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    } = new()
    {
        Name = "Capsule",
        Shape = SliderThumbShape.Capsule,
        Width = FlyoutSliderLayout.DefaultThumbWidth,
        Height = FlyoutSliderLayout.DefaultThumbHeight
    };

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width)
            ? FlyoutSliderLayout.DefaultMeasureWidth
            : availableSize.Width;
        double hitHeight = FlyoutSliderLayout.TrackHeight + HitTestVerticalPadding * 2.0;
        if (TickValues is { Count: > 0 })
        {
            hitHeight = Math.Max(hitHeight, FlyoutSliderLayout.TrackHeight
                + 2 * (FlyoutSliderLayout.TickGap + FlyoutSliderLayout.TickHeight));
        }
        double secondaryThumbHeight = SecondaryThumb?.Height ?? 0;
        double height = Math.Max(hitHeight, Math.Max(val1: 1, Math.Max(Thumb.Height, secondaryThumbHeight)));
        return new Size(width, height);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double width = Math.Max(val1: 0, Bounds.Width);
        double height = Math.Max(val1: 1, Bounds.Height);
        if (width <= 0) return;

        context.DrawRectangle(Brushes.Transparent, pen: null, new Rect(x: 0, y: 0, width, height));

        double thumbWidth = Math.Max(val1: 1, Thumb.Width);
        double thumbHeight = Math.Max(val1: 1, Thumb.Height);
        double trackY = CalculateCenteredTop(height, FlyoutSliderLayout.TrackHeight);
        double progressValue = ProgressValueOverride ?? Value;
        Color progressColor = ProgressValueOverride.HasValue
            ? ProgressOverrideColor ?? ProgressColor
            : ProgressColor;

        Rect track = new(x: 0, trackY, width, FlyoutSliderLayout.TrackHeight);
        DrawTrack(context, track, width, trackY);
        if (SecondaryValue.HasValue && SecondaryOpacity > 0)
        {
            Color secondaryProgressColor = SecondaryProgressColor ?? ProgressColor;
            DrawValueProgress(
                context,
                trackY,
                width,
                SecondaryValue.Value,
                secondaryProgressColor,
                SecondaryOpacity);
        }

        DrawValueProgress(context, trackY, width, progressValue, progressColor, opacity: 1);

        double peakExtent = ValuePosition(width, Value);
        double peakRadius = FlyoutSliderLayout.TrackHeight / 2.0;
        if (PeakValues.Max > 0)
        {
            double stereoWidth = CalculatePeakWidth(peakExtent, PeakValues.Max, peakRadius);
            DrawRoundedRect(
                context,
                new Rect(x: 0, trackY, stereoWidth, FlyoutSliderLayout.TrackHeight),
                MeterPeakStereoColor);
        }

        if (PeakValues.Min > 0)
        {
            double baseWidth = CalculatePeakWidth(peakExtent, PeakValues.Min, peakRadius);
            DrawRoundedRect(
                context,
                new Rect(x: 0, trackY, baseWidth, FlyoutSliderLayout.TrackHeight),
                MeterPeakColor);
        }

        DrawTicks(context, width, thumbWidth, trackY);
        Rect thumb = ThumbRect(width, height, thumbWidth, thumbHeight, Value);

        if (PreviewValue.HasValue && IsVisibleTranslucent(PreviewOpacity))
        {
            DrawThumbFillCutoutAtValue(
                context,
                track,
                width,
                height,
                thumbWidth,
                thumbHeight,
                PreviewValue.Value,
                Thumb);
        }

        if (SecondaryValue.HasValue && SecondaryOpacity > 0)
        {
            SliderThumbGlyphOption secondaryThumb = SecondaryThumb ?? Thumb;
            double secondaryThumbWidth = Math.Max(val1: 1, secondaryThumb.Width);
            double secondaryThumbHeight = Math.Max(val1: 1, secondaryThumb.Height);
            if (IsVisibleTranslucent(SecondaryOpacity))
            {
                DrawThumbFillCutoutAtValue(
                    context,
                    track,
                    width,
                    height,
                    secondaryThumbWidth,
                    secondaryThumbHeight,
                    SecondaryValue.Value,
                    secondaryThumb);
            }
        }

        if (IsVisibleTranslucent(ThumbOpacity))
            DrawThumbFillCutout(context, track, thumb, Thumb, TrackColorAt(Value));

        if (PreviewValue.HasValue && PreviewOpacity > 0)
        {
            DrawThumbAtValue(context, width, height, thumbWidth, thumbHeight, PreviewValue.Value, PreviewOpacity,
                Thumb);
        }

        if (SecondaryValue.HasValue && SecondaryOpacity > 0)
        {
            SliderThumbGlyphOption secondaryThumb = SecondaryThumb ?? Thumb;
            double secondaryThumbWidth = Math.Max(val1: 1, secondaryThumb.Width);
            double secondaryThumbHeight = Math.Max(val1: 1, secondaryThumb.Height);
            DrawThumbAtValue(
                context,
                width,
                height,
                secondaryThumbWidth,
                secondaryThumbHeight,
                SecondaryValue.Value,
                SecondaryOpacity,
                secondaryThumb);
        }

        DrawThumb(context, thumb, ThumbOpacity, Thumb);

        if (IndicatorValue.HasValue && IndicatorOpacity > 0 && !string.IsNullOrEmpty(IndicatorGlyph))
            DrawIndicator(context, width, height, IndicatorValue.Value);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled) return;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;

        Focus();
        BeginUserAdjustment();
        _dragging = true;
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(this);
        DragStarted?.Invoke(this, EventArgs.Empty);
        SetValueFromPoint(e.GetPosition(this).X, notify: true);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        SetValueFromPoint(e.GetPosition(this).X, notify: true);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        SetValueFromPoint(e.GetPosition(this).X, notify: true);
        EndDrag(e.Pointer);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!_dragging) return;
        EndDrag(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!IsEnabled) return;

        double step = (e.KeyModifiers & KeyModifiers.Control) != 0
            ? CoarseWheelStep ?? WheelStep
            : WheelStep;

        // A horizontal wheel or swipe is left to an enclosing horizontal scroller
        if (step <= 0 || e.Delta.Y == 0) return;

        e.Handled = true;
        int steps = _wheelSteps.Add(e.Delta.Y);
        if (steps == 0) return;

        BeginUserAdjustment();
        ApplyValueDelta(steps * step);
        EndUserAdjustment();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _wheelSteps.Reset();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled) return;

        switch (e.Key)
        {
            case Key.Up:
            case Key.Right:
                BeginUserAdjustment();
                ApplyValueDelta(KeyboardStep);
                EndUserAdjustment();
                e.Handled = true;
                break;
            case Key.Down:
            case Key.Left:
                BeginUserAdjustment();
                ApplyValueDelta(-KeyboardStep);
                EndUserAdjustment();
                e.Handled = true;
                break;
            case Key.PageUp:
                BeginUserAdjustment();
                ApplyValueDelta(LargeKeyboardStep);
                EndUserAdjustment();
                e.Handled = true;
                break;
            case Key.PageDown:
                BeginUserAdjustment();
                ApplyValueDelta(-LargeKeyboardStep);
                EndUserAdjustment();
                e.Handled = true;
                break;
            case Key.Home:
                BeginUserAdjustment();
                SetValueAndNotify(HomeTarget());
                EndUserAdjustment();
                e.Handled = true;
                break;
            case Key.End:
                BeginUserAdjustment();
                SetValueAndNotify(Maximum);
                EndUserAdjustment();
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Moves the value by <paramref name="delta"/> as one user adjustment, the way a wheel notch or arrow key does, for
    /// input the slider does not receive itself, such as a held global hotkey. A disabled slider ignores it.
    /// </summary>
    public void AdjustByUser(double delta)
    {
        if (!IsEnabled || delta == 0 || !double.IsFinite(delta)) return;

        BeginUserAdjustment();
        ApplyValueDelta(delta);
        EndUserAdjustment();
    }

    private void SetValueFromPoint(double x, bool notify)
    {
        double width = Math.Max(val1: 1, Bounds.Width);
        double thumbWidth = Math.Max(val1: 1, Thumb.Width);
        double trackStart = thumbWidth / 2.0;
        double trackEnd = width - thumbWidth / 2.0;
        double trackLength = Math.Max(val1: 1, trackEnd - trackStart);
        SetValueAndNotify(Denormalize(Math.Clamp((x - trackStart) / trackLength, min: 0, max: 1)), notify);
    }

    private void ApplyValueDelta(double delta)
    {
        double current = Value;
        double target = current + delta;
        if (StopAtOrigin && TryGetOrigin(out double origin)
            && ((current > origin && target < origin) || (current < origin && target > origin)))
            target = origin;
        SetValueAndNotify(target);
    }

    private double HomeTarget() =>
        StopAtOrigin && TryGetOrigin(out double origin) && Value > origin && LowestValue < origin
            ? origin
            : LowestValue;

    private void SetValueAndNotify(double value, bool notify = true)
    {
        double previous = Value;
        Value = value;
        if (notify && Math.Abs(previous - Value) >= 0.001)
            ValueChanged?.Invoke(this, Value);
    }

    private void EndDrag(IPointer? pointer)
    {
        _dragging = false;
        IPointer? capturedPointer = pointer ?? _capturedPointer;
        _capturedPointer = null;
        capturedPointer?.Capture(null);
        DragCompleted?.Invoke(this, EventArgs.Empty);
        EndUserAdjustment();
    }

    /// <summary>Releases pointer capture and subscribers owned by a retired UI generation.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        IPointer? capturedPointer = _capturedPointer;
        _capturedPointer = null;
        _dragging = false;
        _userAdjustmentDepth = 0;
        if (capturedPointer != null)
        {
            try
            {
                capturedPointer.Capture(null);
            }
            catch (Exception exception)
            {
                TADNLog.Log($"FlyoutSlider pointer release failed: {exception.Message}");
            }
        }

        ValueChanged = null;
        UserAdjustmentStarted = null;
        UserAdjustmentCompleted = null;
        DragStarted = null;
        DragCompleted = null;
        Cursor = null;
    }

    /// <summary>
    /// Gets whether a user adjustment is in progress: a pointer drag, or a wheel notch or key press while it runs.
    /// <see cref="UserAdjustmentStarted"/> and <see cref="UserAdjustmentCompleted"/> fire once per outermost
    /// adjustment, so a wheel notch or key during a drag never ends the drag's gesture early.
    /// </summary>
    public bool IsUserAdjusting => _userAdjustmentDepth > 0;

    private void BeginUserAdjustment()
    {
        if (_userAdjustmentDepth++ == 0) UserAdjustmentStarted?.Invoke(this, EventArgs.Empty);
    }

    private void EndUserAdjustment()
    {
        if (_userAdjustmentDepth == 0) return;
        if (--_userAdjustmentDepth == 0) UserAdjustmentCompleted?.Invoke(this, EventArgs.Empty);
    }

    private double Range => Math.Max(val1: 0.001, Maximum - Minimum);

    private double LowestValue => LowerLimit is { } limit ? Math.Clamp(limit, Minimum, Maximum) : Minimum;

    private double ClampValue(double value) => Math.Clamp(value, LowestValue, Maximum);

    private bool TryGetOrigin(out double origin)
    {
        origin = Origin ?? double.NaN;
        return double.IsFinite(origin) && origin > Minimum && origin < Maximum;
    }

    /// <summary>Track share, 0..1, of a value; piecewise around the origin when <see cref="OriginFraction"/> is set.</summary>
    internal double Normalize(double value)
    {
        double clamped = Math.Clamp(value, Minimum, Maximum);
        if (OriginFraction is { } fraction && TryGetOrigin(out double origin))
        {
            return clamped < origin
                ? fraction * (clamped - Minimum) / (origin - Minimum)
                : fraction + (1.0 - fraction) * (clamped - origin) / (Maximum - origin);
        }

        return Math.Clamp((clamped - Minimum) / Range, min: 0, max: 1);
    }

    internal double Denormalize(double share)
    {
        if (OriginFraction is { } fraction && TryGetOrigin(out double origin))
        {
            return share < fraction
                ? Minimum + share / fraction * (origin - Minimum)
                : origin + (share - fraction) / (1.0 - fraction) * (Maximum - origin);
        }

        return Minimum + share * Range;
    }

    private double ThumbLeft(double width, double thumbWidth, double value)
    {
        double available = Math.Max(val1: 0, width - thumbWidth);
        return available * Normalize(value);
    }

    private double ValuePosition(double width, double value) => Math.Max(val1: 0, width) * Normalize(value);

    private Color TrackColorAt(double value) =>
        TryGetOrigin(out double origin) && value < origin ? BelowOriginTrackColor ?? TrackColor : TrackColor;

    /// <summary>
    /// Draws the track, the part below the origin in its own color and the part below <see cref="LowerLimit"/>
    /// faded, because the value cannot go there.
    /// </summary>
    private void DrawTrack(DrawingContext context, Rect track, double width, double trackY)
    {
        DrawRoundedRect(context, track, TrackColor);
        if (!TryGetOrigin(out double origin)) return;

        Color below = BelowOriginTrackColor ?? TrackColor;
        double originX = ValuePosition(width, origin);
        double limitX = LowestValue > Minimum ? ValuePosition(width, Math.Min(LowestValue, origin)) : 0;
        if (limitX > 0)
        {
            DrawRoundedRect(
                context,
                new Rect(x: 0, trackY, limitX, FlyoutSliderLayout.TrackHeight),
                WithOpacity(below, SecondaryOpacity));
        }

        if (originX > limitX)
            DrawRoundedRect(context, new Rect(limitX, trackY, originX - limitX, FlyoutSliderLayout.TrackHeight), below);
    }

    /// <summary>Draws the fill for <paramref name="value"/>: from the origin when one applies, else from the start.</summary>
    private void DrawValueProgress(
        DrawingContext context,
        double trackY,
        double width,
        double value,
        Color color,
        double opacity)
    {
        if (!TryGetOrigin(out double origin))
        {
            DrawProgress(context, trackY, width, ValuePosition(width, value), color, opacity);
            return;
        }

        double originX = ValuePosition(width, origin);
        double valueX = ValuePosition(width, value);
        if (valueX > originX)
            DrawSpan(context, trackY, originX, valueX, color, opacity);
        else if (valueX < originX)
            DrawSpan(context, trackY, valueX, originX, BelowOriginProgressColor ?? color, opacity);
    }

    private void DrawSpan(DrawingContext context, double trackY, double left, double right, Color color, double opacity)
    {
        if (right - left <= 0 || opacity <= 0) return;

        DrawRoundedRect(
            context,
            new Rect(left, trackY, right - left, FlyoutSliderLayout.TrackHeight),
            WithOpacity(color, opacity),
            FlyoutSliderLayout.TrackHeight / 2.0);
    }

    private void DrawTicks(DrawingContext context, double width, double thumbWidth, double trackY)
    {
        if (TickValues is not { Count: > 0 } ticks || TickColor.A == 0) return;

        double tickHeight = FlyoutSliderLayout.TickHeight;
        double tickGap = FlyoutSliderLayout.TickGap;
        double tickThickness = FlyoutSliderLayout.TickThickness;
        if (tickHeight <= 0 || tickThickness <= 0) return;

        IPen pen = TickPen(WithOpacity(TickColor, FlyoutSliderLayout.TickOpacity), tickThickness);
        double topEnd = trackY - tickGap;
        double bottomStart = trackY + FlyoutSliderLayout.TrackHeight + tickGap;
        for (int index = 0; index < ticks.Count; index++)
        {
            double value = ticks[index];
            if (!double.IsFinite(value) || value < Minimum || value > Maximum) continue;

            double x = ThumbLeft(width, thumbWidth, value) + thumbWidth / 2.0;
            context.DrawLine(pen, new Point(x, topEnd - tickHeight), new Point(x, topEnd));
            context.DrawLine(pen, new Point(x, bottomStart), new Point(x, bottomStart + tickHeight));
        }
    }

    private Rect ThumbRect(double width, double height, double thumbWidth, double thumbHeight, double value) =>
        new(
            ThumbLeft(width, thumbWidth, value),
            CalculateCenteredTop(height, thumbHeight),
            thumbWidth,
            thumbHeight);

    /// <summary>Returns an exact centered position without introducing a shape-specific pixel offset.</summary>
    internal static double CalculateCenteredTop(double containerHeight, double contentHeight) =>
        (containerHeight - contentHeight) / 2.0;

    /// <summary>Compensates for the rounded cap without drawing beyond the volume extent.</summary>
    internal static double CalculatePeakWidth(double peakExtent, float peak, double radius)
    {
        double clampedPeak = Math.Clamp(peak, min: 0f, max: 1f);
        return Math.Min(peakExtent, (peakExtent + radius) * clampedPeak);
    }

    private void DrawThumbAtValue(
        DrawingContext context,
        double width,
        double height,
        double thumbWidth,
        double thumbHeight,
        double value,
        double opacity,
        SliderThumbGlyphOption thumb) =>
        DrawThumb(context, ThumbRect(width, height, thumbWidth, thumbHeight, value), opacity, thumb);

    /// <summary>
    /// Draws a track-colored thumb silhouette over filled regions before translucent thumbs render.
    /// </summary>
    private void DrawThumbFillCutoutAtValue(
        DrawingContext context,
        Rect clip,
        double width,
        double height,
        double thumbWidth,
        double thumbHeight,
        double value,
        SliderThumbGlyphOption thumb) =>
        DrawThumbFillCutout(
            context,
            clip,
            ThumbRect(width, height, thumbWidth, thumbHeight, value),
            thumb,
            TrackColorAt(value));

    /// <summary>
    /// Draws a track-colored thumb silhouette over filled regions before translucent thumbs render.
    /// </summary>
    private void DrawThumbFillCutout(
        DrawingContext context,
        Rect clip,
        Rect thumbBounds,
        SliderThumbGlyphOption thumb,
        Color trackColor)
    {
        using (context.PushClip(clip))
            DrawThumbShape(context, thumbBounds, thumb, trackColor);
    }

    /// <summary>
    /// Draws a thumb with the requested opacity.
    /// </summary>
    private void DrawThumb(DrawingContext context, Rect thumbBounds, double opacity, SliderThumbGlyphOption thumb) =>
        DrawThumbShape(context, thumbBounds, thumb, WithOpacity(ThumbColor, opacity));

    /// <summary>
    /// Draws the slider thumb geometry with an explicit color.
    /// </summary>
    private void DrawThumbShape(
        DrawingContext context,
        Rect thumbBounds,
        SliderThumbGlyphOption thumb,
        Color color)
    {
        if (thumb.IsCapsule)
        {
            context.DrawRectangle(
                BrushFor(color),
                pen: null,
                new RoundedRect(thumbBounds, FlyoutSliderLayout.CapsuleCornerRadius));
            return;
        }

        using TextLayout text = new(
            thumb.Glyph,
            new Typeface(thumb.FontFamily),
            thumb.FontSize,
            BrushFor(color),
            textWrapping: TextWrapping.NoWrap,
            maxLines: 1);

        double x = thumbBounds.Center.X - text.Width / 2.0;
        double y = thumbBounds.Center.Y - text.Height / 2.0;

        if (Math.Abs(thumb.XScale - 1.0) < 0.001)
        {
            text.Draw(context, new Point(x, y));
            return;
        }

        using (context.PushTransform(Matrix.CreateTranslation(-thumbBounds.Center.X, -thumbBounds.Center.Y)))
        using (context.PushTransform(Matrix.CreateScale(thumb.XScale, yScale: 1.0)))
        using (context.PushTransform(Matrix.CreateTranslation(thumbBounds.Center.X, thumbBounds.Center.Y)))
            text.Draw(context, new Point(x, y));
    }

    /// <summary>
    /// Returns true when a visible thumb needs the fill cut out behind it.
    /// </summary>
    private static bool IsVisibleTranslucent(double opacity) =>
        opacity is > 0 and < 0.999;

    private void DrawIndicator(DrawingContext context, double width, double height, double value)
    {
        double indicatorSize = Math.Max(val1: 1, IndicatorWidth);
        SliderThumbGlyphOption indicatorThumb = new()
        {
            Name = "CurveIndicator", Shape = SliderThumbShape.Capsule, Width = indicatorSize, Height = indicatorSize
        };
        Rect indicatorBounds = ThumbRect(width, height, indicatorSize, indicatorSize, value);
        DrawThumbShape(
            context,
            indicatorBounds,
            indicatorThumb,
            WithOpacity(IndicatorColor, IndicatorOpacity));
    }

    private void DrawRoundedRect(DrawingContext context, Rect rect, Color color, double radius = double.NaN) =>
        context.DrawRectangle(
            BrushFor(color),
            pen: null,
            new RoundedRect(rect, double.IsNaN(radius) ? FlyoutSliderLayout.TrackHeight / 2.0 : radius));

    /// <summary>Returns a shared immutable brush, so rendering a frame allocates no brushes.</summary>
    private ImmutableSolidColorBrush BrushFor(Color color)
    {
        if (_brushes.TryGetValue(color, out ImmutableSolidColorBrush? brush)) return brush;

        // The slider draws a handful of colours; a palette or opacity change replaces the whole set
        if (_brushes.Count >= MaxCachedBrushes) _brushes.Clear();
        brush = new ImmutableSolidColorBrush(color);
        _brushes[color] = brush;
        return brush;
    }

    private ImmutablePen TickPen(Color color, double thickness)
    {
        if (_tickPen is { } pen && _tickPenColor == color && Math.Abs(pen.Thickness - thickness) < 0.001) return pen;

        _tickPenColor = color;
        _tickPen = new ImmutablePen(BrushFor(color), thickness);
        return _tickPen;
    }

    /// <summary>
    /// Draws a full-height slider progress segment.
    /// </summary>
    private void DrawProgress(
        DrawingContext context,
        double trackY,
        double width,
        double progressWidth,
        Color color,
        double opacity)
    {
        if (progressWidth <= 0 || opacity <= 0) return;

        DrawRoundedRect(
            context,
            new Rect(x: 0, trackY, Math.Min(width, progressWidth), FlyoutSliderLayout.TrackHeight),
            WithOpacity(color, opacity),
            FlyoutSliderLayout.TrackHeight / 2.0);
    }

    private void SetColor(ref Color field, Color value)
    {
        if (field == value) return;
        field = value;
        InvalidateVisual();
    }

    private void SetUnitInterval(ref double field, double value)
    {
        double next = Math.Clamp(value, min: 0, max: 1);
        if (Math.Abs(field - next) < 0.001) return;
        field = next;
        InvalidateVisual();
    }

    private static Color WithOpacity(Color color, double opacity) =>
        Color.FromArgb((byte)Math.Round(color.A * Math.Clamp(opacity, min: 0, max: 1)), color.R, color.G, color.B);
}
