using TrayAppDotNETCommon.UI.Controls;

namespace TrayAppDotNETCommon.UI;

/// <summary>
/// A slider a held hotkey can select in a flyout. <see cref="Key"/> names what the slider controls, such as a device
/// ID, and stays the same across content rebuilds, so the selection survives them.
/// </summary>
public sealed record FlyoutHotkeyTarget(string Key, FlyoutSlider Slider);
