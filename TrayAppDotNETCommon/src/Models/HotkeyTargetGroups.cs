using System.Xml.Serialization;
using TrayAppDotNETCommon.Serialization;

namespace TrayAppDotNETCommon.Models;

/// <summary>
/// One group of a held hotkey's selection order, such as the default device or the displays: where its targets come
/// in the order Left and Right move through, and whether they come at all. An app persists a list of its own sealed
/// subclass, in order, and repairs it on load with <see cref="HotkeyTargetGroups.Normalize{TSetting, TGroup}"/>.
/// </summary>
public abstract class HotkeyTargetGroupSettingBase<TGroup> : ITrayXmlUnknownValueHandler
    where TGroup : struct, Enum
{
    [XmlAttribute]
    public TGroup Group { get; set; }

    [XmlAttribute]
    public bool IsIncluded { get; set; } = true;

    /// <summary>True when the stored group name is not one this build knows; load drops such an entry.</summary>
    [XmlIgnore]
    public bool HasUnknownGroup { get; private set; }

    void ITrayXmlUnknownValueHandler.OnTrayXmlUnknownValue(string memberName, string value)
    {
        if (memberName == nameof(Group)) HasUnknownGroup = true;
    }
}

/// <summary>Builds and repairs held hotkey selection orders.</summary>
public static class HotkeyTargetGroups
{
    /// <summary>Every group of <typeparamref name="TGroup"/>, included, in declaration order (the default).</summary>
    public static List<TSetting> CreateDefault<TSetting, TGroup>()
        where TSetting : HotkeyTargetGroupSettingBase<TGroup>, new()
        where TGroup : struct, Enum =>
        [.. Enum.GetValues<TGroup>().Select(static group => new TSetting { Group = group })];

    /// <summary>
    /// Repairs a loaded order in place: drops groups this build does not know and repeats of a group, keeping the
    /// first, then appends every missing group, included, in declaration order. Returns true when the list changed.
    /// </summary>
    public static bool Normalize<TSetting, TGroup>(List<TSetting> groups)
        where TSetting : HotkeyTargetGroupSettingBase<TGroup>, new()
        where TGroup : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(groups);

        int countBefore = groups.Count;
        HashSet<TGroup> seen = [];
        groups.RemoveAll(setting =>
            setting.HasUnknownGroup || !Enum.IsDefined(setting.Group) || !seen.Add(setting.Group));
        bool changed = groups.Count != countBefore;

        foreach (TGroup group in Enum.GetValues<TGroup>())
        {
            if (!seen.Add(group)) continue;

            groups.Add(new TSetting { Group = group });
            changed = true;
        }

        return changed;
    }

    /// <summary>The included groups in their order.</summary>
    public static List<TGroup> IncludedInOrder<TSetting, TGroup>(IEnumerable<TSetting> groups)
        where TSetting : HotkeyTargetGroupSettingBase<TGroup>
        where TGroup : struct, Enum =>
        [.. groups.Where(static setting => setting.IsIncluded).Select(static setting => setting.Group)];
}
