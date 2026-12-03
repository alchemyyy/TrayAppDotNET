using System.Diagnostics.CodeAnalysis;
using System.Xml.Serialization;

namespace TaskManagerTrayAppDotNET.Models;

/// <summary>Whether a Performance device draws its graph in the tray icon.</summary>
public enum PerformanceDeviceTrayGraph
{
    /// <summary>The device kind's own choice: the CPU's graph shows, every other device's doesn't.</summary>
    Default,
    Shown,
    Hidden
}

/// <summary>The tray icon edge a Performance device's graph grows from.</summary>
public enum PerformanceDeviceTrayGraphEdge
{
    /// <summary>Rises from the bottom edge, as the Performance graphs do.</summary>
    Bottom,

    /// <summary>Hangs upside down from the top edge, which is its zero.</summary>
    Top
}

/// <summary>
/// The user's changes to one Performance device card, keyed by the device's stable ID. An empty text or color means
/// the card's default, so a default customization is never stored.
/// </summary>
public sealed class PerformanceDeviceCardCustomization
{
    /// <summary>Line count value that keeps the device kind's default number of lines.</summary>
    public const int DefaultLineCount = -1;

    /// <summary>Most lines a card shows under its title.</summary>
    public const int MaximumLineCount = 2;

    [XmlAttribute]
    [AllowNull]
    public string DeviceID
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;

    /// <summary>Replaces the card title, e.g. <c>GPU 0</c>.</summary>
    [XmlAttribute]
    [AllowNull]
    public string Title
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;

    /// <summary>Replaces the device description, the text the <c>{description}</c> value inserts.</summary>
    [XmlAttribute]
    [AllowNull]
    public string Description
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;

    /// <summary>Lines under the title, 0 to <see cref="MaximumLineCount"/>, or <see cref="DefaultLineCount"/>.</summary>
    [XmlAttribute]
    public int LineCount { get; set; } = DefaultLineCount;

    [XmlAttribute]
    [AllowNull]
    public string FirstLineFormat
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;

    [XmlAttribute]
    [AllowNull]
    public string SecondLineFormat
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;

    /// <summary>Base graph color as <c>#RRGGBB</c>; the card's other graph colors are shades of it.</summary>
    [XmlAttribute]
    [AllowNull]
    public string AccentColor
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;

    /// <summary>Regex replacements applied, top to bottom, to the device description.</summary>
    [XmlArray("DescriptionReplacements")]
    [XmlArrayItem("Rule")]
    public List<PerformanceTextReplacementRule> DescriptionReplacements { get; set; } = [];

    /// <summary>Whether the device draws its graph in the tray icon.</summary>
    [XmlAttribute]
    public PerformanceDeviceTrayGraph TrayGraph { get; set; } = PerformanceDeviceTrayGraph.Default;

    /// <summary>The tray icon edge the device's graph grows from.</summary>
    [XmlAttribute]
    public PerformanceDeviceTrayGraphEdge TrayGraphEdge { get; set; } = PerformanceDeviceTrayGraphEdge.Bottom;

    [XmlIgnore]
    public bool IsDefault =>
        Title.Length == 0
        && Description.Length == 0
        && LineCount == DefaultLineCount
        && FirstLineFormat.Length == 0
        && SecondLineFormat.Length == 0
        && AccentColor.Length == 0
        && DescriptionReplacements.Count == 0
        && TrayGraph == PerformanceDeviceTrayGraph.Default
        && TrayGraphEdge == PerformanceDeviceTrayGraphEdge.Bottom;

    /// <summary>Returns the line format at <paramref name="lineIndex"/>, empty for the default.</summary>
    public string GetLineFormat(int lineIndex) => lineIndex == 0 ? FirstLineFormat : SecondLineFormat;

    /// <summary>Sets the line format at <paramref name="lineIndex"/>; empty restores the default.</summary>
    public void SetLineFormat(int lineIndex, string format)
    {
        if (lineIndex == 0) FirstLineFormat = format;
        else SecondLineFormat = format;
    }

    /// <summary>
    /// Shows or hides the device's graph in the tray icon. The kind's own choice is stored as the default, so the card
    /// follows any later change to it.
    /// </summary>
    public void SetShowsTrayGraph(PerformanceDeviceKind kind, bool isShown) =>
        TrayGraph = isShown == ShowsTrayGraphByDefault(kind)
            ? PerformanceDeviceTrayGraph.Default
            : isShown
                ? PerformanceDeviceTrayGraph.Shown
                : PerformanceDeviceTrayGraph.Hidden;

    public PerformanceDeviceCardCustomization Clone() =>
        new()
        {
            DeviceID = DeviceID,
            Title = Title,
            Description = Description,
            LineCount = LineCount,
            FirstLineFormat = FirstLineFormat,
            SecondLineFormat = SecondLineFormat,
            AccentColor = AccentColor,
            DescriptionReplacements = DescriptionReplacements
                .Select(static rule => new PerformanceTextReplacementRule
                {
                    MatchPattern = rule.MatchPattern,
                    Replacement = rule.Replacement
                })
                .ToList(),
            TrayGraph = TrayGraph,
            TrayGraphEdge = TrayGraphEdge
        };

    /// <summary>Clamps an out-of-range line count to the default.</summary>
    public static int NormalizeLineCount(int lineCount) =>
        lineCount is >= 0 and <= MaximumLineCount ? lineCount : DefaultLineCount;

    /// <summary>Maps an undefined tray graph choice to the default.</summary>
    public static PerformanceDeviceTrayGraph NormalizeTrayGraph(PerformanceDeviceTrayGraph trayGraph) =>
        Enum.IsDefined(trayGraph) ? trayGraph : PerformanceDeviceTrayGraph.Default;

    /// <summary>Maps an undefined tray graph edge to the bottom.</summary>
    public static PerformanceDeviceTrayGraphEdge NormalizeTrayGraphEdge(PerformanceDeviceTrayGraphEdge edge) =>
        Enum.IsDefined(edge) ? edge : PerformanceDeviceTrayGraphEdge.Bottom;

    /// <summary>Whether a device kind's graph shows in the tray icon until its card says otherwise: only the CPU's does.</summary>
    public static bool ShowsTrayGraphByDefault(PerformanceDeviceKind kind) => kind == PerformanceDeviceKind.CPU;

    /// <summary>Whether a device with this card, or with none, draws its graph in the tray icon.</summary>
    public static bool ShowsTrayGraph(PerformanceDeviceCardCustomization? card, PerformanceDeviceKind kind) =>
        card?.TrayGraph switch
        {
            PerformanceDeviceTrayGraph.Shown => true,
            PerformanceDeviceTrayGraph.Hidden => false,
            _ => ShowsTrayGraphByDefault(kind)
        };
}

/// <summary>One regex replacement on a Performance device card's description.</summary>
public sealed class PerformanceTextReplacementRule
{
    [XmlAttribute]
    [AllowNull]
    public string MatchPattern
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;

    [XmlAttribute]
    [AllowNull]
    public string Replacement
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;
}

/// <summary>Normalizes and edits the persisted Performance device card customizations.</summary>
internal static class PerformanceDeviceCardCustomizationCollection
{
    /// <summary>
    /// Copies the customizations, dropping entries without a device, default ones, and earlier duplicates of a
    /// device, so the last entry for a device wins.
    /// </summary>
    public static List<PerformanceDeviceCardCustomization> Normalize(
        IEnumerable<PerformanceDeviceCardCustomization?>? cards)
    {
        List<PerformanceDeviceCardCustomization> normalized = [];
        if (cards == null) return normalized;

        foreach (PerformanceDeviceCardCustomization? card in cards)
        {
            if (card == null || string.IsNullOrWhiteSpace(card.DeviceID)) continue;

            PerformanceDeviceCardCustomization copy = card.Clone();
            copy.LineCount = PerformanceDeviceCardCustomization.NormalizeLineCount(copy.LineCount);
            copy.TrayGraph = PerformanceDeviceCardCustomization.NormalizeTrayGraph(copy.TrayGraph);
            copy.TrayGraphEdge = PerformanceDeviceCardCustomization.NormalizeTrayGraphEdge(copy.TrayGraphEdge);
            copy.DescriptionReplacements.RemoveAll(static rule => rule == null);
            normalized.RemoveAll(existing => IsSameDevice(existing.DeviceID, copy.DeviceID));
            if (!copy.IsDefault) normalized.Add(copy);
        }

        return normalized;
    }

    /// <summary>Returns the customization stored for a device, or null when its card is the default.</summary>
    public static PerformanceDeviceCardCustomization? Find(
        IReadOnlyList<PerformanceDeviceCardCustomization> cards,
        string deviceID)
    {
        for (int cardIndex = 0; cardIndex < cards.Count; cardIndex++)
        {
            if (IsSameDevice(cards[cardIndex].DeviceID, deviceID)) return cards[cardIndex];
        }

        return null;
    }

    /// <summary>Returns a copy of the list with one device's customization replaced, or removed when default.</summary>
    public static List<PerformanceDeviceCardCustomization> Replace(
        IReadOnlyList<PerformanceDeviceCardCustomization> cards,
        PerformanceDeviceCardCustomization card)
    {
        List<PerformanceDeviceCardCustomization> updated = new(cards.Count + 1);
        for (int cardIndex = 0; cardIndex < cards.Count; cardIndex++)
        {
            if (!IsSameDevice(cards[cardIndex].DeviceID, card.DeviceID)) updated.Add(cards[cardIndex]);
        }

        updated.Add(card);
        return Normalize(updated);
    }

    private static bool IsSameDevice(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal);
}
