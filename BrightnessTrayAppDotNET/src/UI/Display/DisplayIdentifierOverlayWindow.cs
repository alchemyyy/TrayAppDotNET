using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using BrightnessTrayAppDotNET.Interop.DisplayIdentifier;
using TrayAppDotNETCommon.UI;

namespace BrightnessTrayAppDotNET.UI.Display;

public sealed class DisplayIdentifierOverlayWindow : Window
{
    private readonly int _pxLeft;
    private readonly int _pxTop;
    private readonly int _pxWidth;
    private readonly int _pxHeight;

    public DisplayIdentifierOverlayWindow(int displayNumber, int pxLeft, int pxTop, int pxWidth, int pxHeight)
    {
        ControlNameScope controlNames = ControlNameScope.For(this);
        _pxLeft = pxLeft;
        _pxTop = pxTop;
        _pxWidth = Math.Max(val1: 1, pxWidth);
        _pxHeight = Math.Max(val1: 1, pxHeight);

        double DPIScale = DisplayIdentifierOverlayNative.ResolveDPIScale(_pxLeft, _pxTop, _pxWidth, _pxHeight);

        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        CanResize = false;
        SizeToContent = SizeToContent.Manual;
        Position = new PixelPoint(_pxLeft, _pxTop);
        Width = _pxWidth / DPIScale;
        Height = _pxHeight / DPIScale;
        Focusable = false;
        IsHitTestVisible = false;

        Grid content = BuildContent(displayNumber, controlNames);
        controlNames.AssignLogicalSubtree(content, nameof(DisplayIdentifierOverlayWindow));
        Content = content;
        Opened += OnOpened;
    }

    private static Grid BuildContent(int displayNumber, ControlNameScope controlNames)
    {
        AppTheme theme = AppServices.Theme ?? AppTheme.Default;
        bool isLightTheme = AppTheme.ResolveIsLight(AppServices.Settings, AppServices.Theme);

        TextBlock number = controlNames.Assign(
            new TextBlock
            {
                Text = displayNumber.ToString(CultureInfo.InvariantCulture),
                FontFamily = new FontFamily(TrayAppDotNETCommon.Visuals.TADNFontResolver.SegoeUIFamilyName),
                FontSize = 220,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(theme.DisplayIdentifierForeground.For(isLightTheme)),
                TextAlignment = TextAlignment.Center,
                LineHeight = 230,
                Focusable = false,
                IsHitTestVisible = false
            },
            parentName: "DisplayIdentifier");

        Border card = controlNames.Assign(
            new Border
            {
                Background = Brush(theme.DisplayIdentifierBackground.For(isLightTheme)),
                BorderBrush = Brush(theme.DisplayIdentifierBorder.For(isLightTheme)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(24),
                Padding = new Thickness(horizontal: 56, vertical: 28),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                BoxShadow = new BoxShadows(new BoxShadow
                {
                    Blur = 24, Color = WithOpacity(theme.DisplayIdentifierShadow.For(isLightTheme), opacity: 0.5)
                }),
                Child = number,
                Focusable = false,
                IsHitTestVisible = false
            },
            parentName: "DisplayIdentifier");

        Grid root = new() { Background = Brushes.Transparent, Focusable = false, IsHitTestVisible = false };
        root.Children.Add(card);
        return root;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        IntPtr hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;

        DisplayIdentifierOverlayNative.ApplyOverlayChrome(hwnd, _pxLeft, _pxTop, _pxWidth, _pxHeight);
    }

    protected override void OnClosed(EventArgs e)
    {
        Opened -= OnOpened;
        Content = null;
        base.OnClosed(e);
    }

    private static IBrush Brush(Color color) => TrayAppDotNETBrushes.Solid(color);

    private static Color WithOpacity(Color color, double opacity)
    {
        byte alpha = (byte)Math.Clamp((int)Math.Round(color.A * opacity), min: 0, max: 255);
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }
}
