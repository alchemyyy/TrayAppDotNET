using System.Globalization;
using System.Text;
using Avalonia.Controls;

namespace FanControlTrayAppDotNET.UI.Flyout;

/// <summary>
/// Describes a prospective fan-cell arrangement without creating a subscribed live cell.
/// </summary>
internal sealed record FanDragCellArrangement(FanGroup? GroupSettings, IReadOnlyList<Fan> Fans)
{
    public string? GroupName => GroupSettings?.Name;

    public bool HasGroupHeader => GroupName != null;

    public static FanDragCellArrangement FromCell(FanFlyoutCell cell) =>
        new(cell.GroupSettings, [.. cell.Fans]);
}

internal static class FanDragEngine
{
    private const double SlotPassRatio = 0.62;
    private const double LastGroupFanDropExtensionRatio = 0.5;

    public static FanDragEvaluation Evaluate(FanDragSnapshot snapshot, FanDragBounds drag)
    {
        FanDragPlacement placement = CalculateDragPlacement(snapshot, drag);
        FanDragPreviewPlan preview = CalculatePreviewPlan(snapshot, placement);
        return new FanDragEvaluation(snapshot, drag, placement, preview);
    }

    public static FanDragTrace Trace(FanDragSnapshot snapshot, IEnumerable<FanDragBounds> frames)
    {
        List<FanDragTraceFrame> evaluated = [];
        int index = 0;
        foreach (FanDragBounds frame in frames)
            evaluated.Add(new FanDragTraceFrame(index++, Evaluate(snapshot, frame)));

        return new FanDragTrace(evaluated);
    }

    public static IReadOnlyList<FanDragDebugMarker> CalculateDebugMarkers(FanDragSnapshot snapshot, FanDragBounds drag)
    {
        List<FanDragTarget> targets = BuildTargets(snapshot);
        List<FanDragDebugMarker> markers = [];
        for (int i = 0; i < targets.Count; i++)
        {
            FanDragTarget target = targets[i];
            if (target.IsSource) continue;

            markers.AddRange(target.DebugMarkers(snapshot, drag, SlotPassRatio));
        }

        return
        [
            .. markers
                .Where(marker => double.IsFinite(marker.Y))
                .OrderBy(marker => marker.Y)
        ];
    }

    public static FanDragPlacement CalculateDragPlacement(FanDragSnapshot snapshot, FanDragBounds drag)
    {
        List<FanDragTarget> targets = BuildTargets(snapshot);
        if (targets.Count == 0) return FanDragPlacement.TopLevel(0);

        FanDragPlacement placement = targets[0].PlacementBefore;
        for (int i = 0; i < targets.Count; i++)
        {
            FanDragTarget target = targets[i];
            if (target.IsSource) continue;

            switch (target.HitTest(snapshot, drag, SlotPassRatio))
            {
                case FanDragTargetHit.After:
                    placement = target.PlacementAfter;
                    continue;
                case FanDragTargetHit.Inside:
                    return target.PlacementBefore;
                default:
                    return placement;
            }
        }

        return placement;
    }

    public static FanDragPreviewPlan CalculatePreviewPlan(FanDragSnapshot snapshot, FanDragPlacement placement)
    {
        if (placement is { Kind: FanDragPlacementKind.IntoGroup, GroupCell: not null })
        {
            if (CanReuseSameGroupSourceSlot(snapshot, placement.GroupCell))
            {
                return new FanDragPreviewPlan(
                    CalculateIntoGroupPreviewOffsets(snapshot),
                    CalculateSameGroupFanOffsets(snapshot, placement.GroupCell, placement.GroupFanIndex),
                    GroupDropPreviewCell: null,
                    GroupDropPreviewFanIndex: 0,
                    GroupDropPreviewExpandsUpward: false,
                    RetainsTopLevelPreviewSlot: false);
            }

            int groupIndex = IndexOfDragSlot(snapshot, placement.GroupCell);
            bool expandsUpward = groupIndex >= 0 && snapshot.DragSourceTopLevelIndex > groupIndex;
            bool retainsTopLevelPreviewSlot = expandsUpward && HasRootSource(snapshot);
            IReadOnlyList<FanDragSlotOffset> topLevelOffsets = retainsTopLevelPreviewSlot
                ? CalculateTopLevelPreviewOffsets(snapshot, groupIndex + 1)
                : CalculateIntoGroupPreviewOffsets(snapshot);
            return new FanDragPreviewPlan(
                topLevelOffsets,
                [],
                placement.GroupCell,
                placement.GroupFanIndex,
                expandsUpward,
                retainsTopLevelPreviewSlot);
        }

        return new FanDragPreviewPlan(
            CalculateTopLevelPreviewOffsets(snapshot, placement.TopLevelIndex),
            [],
            GroupDropPreviewCell: null,
            GroupDropPreviewFanIndex: 0,
            GroupDropPreviewExpandsUpward: false,
            RetainsTopLevelPreviewSlot: false);
    }

    private static bool CanReuseSameGroupSourceSlot(FanDragSnapshot snapshot, FanFlyoutCell groupCell) =>
        snapshot.DraggedFan != null
        && IsSameGroup(snapshot.DragSourceCell, groupCell)
        && IndexOfFan(groupCell, snapshot.DraggedFan) >= 0;

    /// <summary>Moves intervening rows into the invisible source row so only one insertion slot remains.</summary>
    private static List<FanDragFanSlotOffset> CalculateSameGroupFanOffsets(
        FanDragSnapshot snapshot,
        FanFlyoutCell groupCell,
        int targetFanIndex)
    {
        Fan? draggedFan = snapshot.DraggedFan;
        if (draggedFan == null) return [];

        int sourceFanIndex = IndexOfFan(groupCell, draggedFan);
        int target = Math.Clamp(targetFanIndex, min: 0, Math.Max(val1: 0, groupCell.Fans.Count - 1));
        if (sourceFanIndex < 0 || target == sourceFanIndex) return [];

        double sourceExtent = Math.Max(val1: 1, snapshot.DragSourceFanSlotHeight);
        double offset = target < sourceFanIndex ? sourceExtent : -sourceExtent;
        List<FanDragFanSlotOffset> offsets = [];
        foreach (FanDragFanSlot slot in snapshot.FanSlots)
        {
            if (!IsSameGroup(slot.Cell, groupCell)) continue;

            bool movesIntoSourceSlot = target < sourceFanIndex
                ? slot.FanIndex >= target && slot.FanIndex < sourceFanIndex
                : slot.FanIndex > sourceFanIndex && slot.FanIndex <= target;
            if (movesIntoSourceSlot)
                offsets.Add(new FanDragFanSlotOffset(slot.Fan, offset));
        }

        return offsets;
    }

    public static IReadOnlyList<FanDragSlotOffset> CalculateTopLevelPreviewOffsets(
        FanDragSnapshot snapshot,
        int targetIndex)
    {
        if (snapshot.Slots.Count == 0) return [];

        bool hasRootSource = HasRootSource(snapshot);
        double sourceExtent = hasRootSource
            ? SourceRootExtent(snapshot)
            : TopLevelPreviewExtent(snapshot);
        if (!hasRootSource)
        {
            return OffsetRange(snapshot, Math.Clamp(targetIndex, min: 0, snapshot.Slots.Count), snapshot.Slots.Count,
                sourceExtent);
        }

        int sourceIndex = snapshot.DragSourceTopLevelIndex;
        int target = Math.Clamp(targetIndex, min: 0, snapshot.Slots.Count - 1);
        if (target < sourceIndex)
            return OffsetRange(snapshot, target, sourceIndex, sourceExtent);

        if (target > sourceIndex)
            return OffsetRange(snapshot, sourceIndex + 1, target + 1, -sourceExtent);

        return [];
    }

    public static IReadOnlyList<FanDragSlotOffset> CalculateIntoGroupPreviewOffsets(FanDragSnapshot snapshot)
    {
        if (!HasRootSource(snapshot)) return [];
        return OffsetRange(snapshot, snapshot.DragSourceTopLevelIndex + 1, snapshot.Slots.Count,
            -SourceRootExtent(snapshot));
    }

    public static int ResolveGroupDropPreviewChildIndex(
        FanFlyoutCell groupCell,
        int groupFanIndex,
        FanFlyoutCell? dragSourceCell,
        Fan? draggedFan,
        int childCount)
    {
        int insertionIndex = 1 + Math.Max(val1: 0, groupFanIndex);
        if (draggedFan != null && IsSameGroup(dragSourceCell, groupCell))
        {
            int sourceFanIndex = IndexOfFan(groupCell, draggedFan);
            if (sourceFanIndex >= 0 && sourceFanIndex <= groupFanIndex)
                insertionIndex++;
        }

        return Math.Clamp(insertionIndex, min: 1, childCount);
    }

    public static List<FanDragCellArrangement> MoveFanToTopLevel(
        IEnumerable<FanFlyoutCell> cells,
        Fan fan,
        int targetIndex) =>
        MoveFanToTopLevel(Arrangements(cells), fan, targetIndex);

    public static List<FanDragCellArrangement> MoveFanToTopLevel(
        IReadOnlyList<FanDragCellArrangement> cells,
        Fan fan,
        int targetIndex)
    {
        List<FanDragCellArrangement> result = [];
        foreach (FanDragCellArrangement cell in cells)
        {
            if (ContainsFan(cell.Fans, fan))
            {
                if (cell.HasGroupHeader)
                {
                    List<Fan> remaining = WithoutFan(cell.Fans, fan);
                    result.Add(new FanDragCellArrangement(cell.GroupSettings, remaining));
                }

                continue;
            }

            result.Add(cell);
        }

        if (fan.Group == null)
        {
            result.Insert(Math.Clamp(targetIndex, min: 0, result.Count),
                new FanDragCellArrangement(GroupSettings: null, [fan]));
        }

        return result;
    }

    public static List<FanDragCellArrangement> MoveFanIntoGroup(
        IEnumerable<FanFlyoutCell> cells,
        Fan fan,
        FanFlyoutCell targetGroup,
        int targetFanIndex) =>
        MoveFanIntoGroup(
            Arrangements(cells),
            fan,
            targetGroup.GroupSettings,
            targetGroup.GroupName,
            targetFanIndex);

    public static List<FanDragCellArrangement> MoveFanIntoGroup(
        IReadOnlyList<FanDragCellArrangement> cells,
        Fan fan,
        FanGroup? targetGroupSettings,
        string? targetGroupName,
        int targetFanIndex)
    {
        List<FanDragCellArrangement> result = [];
        foreach (FanDragCellArrangement cell in cells)
        {
            if (IsSameGroup(cell, targetGroupSettings, targetGroupName))
            {
                List<Fan> fans = WithoutFan(cell.Fans, fan);
                fans.Insert(Math.Clamp(targetFanIndex, min: 0, fans.Count), fan);
                result.Add(new FanDragCellArrangement(cell.GroupSettings, fans));
                continue;
            }

            if (ContainsFan(cell.Fans, fan))
            {
                if (cell.HasGroupHeader)
                {
                    List<Fan> remaining = WithoutFan(cell.Fans, fan);
                    result.Add(new FanDragCellArrangement(cell.GroupSettings, remaining));
                }

                continue;
            }

            result.Add(cell);
        }

        return result;
    }

    private static bool IsSameGroup(
        FanDragCellArrangement cell,
        FanGroup? targetGroupSettings,
        string? targetGroupName)
    {
        if (cell.GroupSettings != null && targetGroupSettings != null)
        {
            return ReferenceEquals(cell.GroupSettings, targetGroupSettings)
                   || string.Equals(cell.GroupName, targetGroupName, StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrWhiteSpace(cell.GroupName)
               && string.Equals(cell.GroupName, targetGroupName, StringComparison.OrdinalIgnoreCase);
    }

    public static int IndexOfFan(FanFlyoutCell cell, Fan fan)
    {
        for (int i = 0; i < cell.Fans.Count; i++)
        {
            if (ReferenceEquals(cell.Fans[i], fan))
                return i;
        }

        return -1;
    }

    public static bool IsSameGroup(FanFlyoutCell? left, FanFlyoutCell? right)
    {
        if (left?.GroupSettings != null && right?.GroupSettings != null)
        {
            return ReferenceEquals(left.GroupSettings, right.GroupSettings)
                   || string.Equals(left.GroupName, right.GroupName, StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrWhiteSpace(left?.GroupName)
               && string.Equals(left.GroupName, right?.GroupName, StringComparison.OrdinalIgnoreCase);
    }

    public static int IndexOfDragSlot(FanDragSnapshot snapshot, FanFlyoutCell cell)
    {
        for (int i = 0; i < snapshot.Slots.Count; i++)
        {
            FanFlyoutCell? candidate = snapshot.Slots[i].Cell;
            if (candidate == null) continue;
            if (ReferenceEquals(candidate, cell)
                || (candidate.GroupSettings != null
                    && cell.GroupSettings != null
                    && ReferenceEquals(candidate.GroupSettings, cell.GroupSettings))
                || (!candidate.HasGroupHeader
                    && !cell.HasGroupHeader
                    && candidate.Fans.Count == 1
                    && cell.Fans.Count == 1
                    && ReferenceEquals(candidate.Fans[0], cell.Fans[0])))
                return i;
        }

        return -1;
    }

    public static List<FanDragFanSlot> GroupFanSlots(
        FanDragSnapshot snapshot,
        FanFlyoutCell groupCell,
        bool excludeDraggedFan)
    {
        List<FanDragFanSlot> slots = [];
        foreach (FanDragFanSlot slot in snapshot.FanSlots)
        {
            if (!IsSameGroup(slot.Cell, groupCell)) continue;
            if (excludeDraggedFan && snapshot.DraggedFan != null && ReferenceEquals(slot.Fan, snapshot.DraggedFan))
                continue;
            slots.Add(slot);
        }

        StableSort.ByAscending(slots, static slot => slot.Top);
        return slots;
    }

    private static List<FanDragCellArrangement> Arrangements(IEnumerable<FanFlyoutCell> cells)
    {
        List<FanDragCellArrangement> arrangements = [];
        foreach (FanFlyoutCell cell in cells)
            arrangements.Add(FanDragCellArrangement.FromCell(cell));
        return arrangements;
    }

    private static bool ContainsFan(IReadOnlyList<Fan> fans, Fan fan)
    {
        for (int i = 0; i < fans.Count; i++)
        {
            if (ReferenceEquals(fans[i], fan))
                return true;
        }

        return false;
    }

    private static List<Fan> WithoutFan(IReadOnlyList<Fan> fans, Fan fan)
    {
        List<Fan> remaining = new(fans.Count);
        for (int i = 0; i < fans.Count; i++)
        {
            if (!ReferenceEquals(fans[i], fan))
                remaining.Add(fans[i]);
        }

        return remaining;
    }

    public static FanDragBounds DragBoundsForHeight(FanDragSnapshot snapshot, FanDragBounds drag, double height)
    {
        double adjustedHeight = Math.Max(val1: 1, height);
        double pointerOffset = Math.Clamp(snapshot.DragPointerOffsetRatio * adjustedHeight, min: 0.0, adjustedHeight);
        double top = drag.PointerY - pointerOffset;
        return new FanDragBounds(top, top + adjustedHeight, adjustedHeight, top + adjustedHeight / 2.0,
            drag.PointerY, drag.MovingDown);
    }

    private static List<FanDragTarget> BuildTargets(FanDragSnapshot snapshot)
    {
        List<FanDragTarget> targets = [];
        for (int rootIndex = 0; rootIndex < snapshot.Slots.Count; rootIndex++)
        {
            FanDragSlot root = snapshot.Slots[rootIndex];
            bool rootIsSource = IsRootSource(snapshot, rootIndex);
            FanFlyoutCell? rootCell = root.Cell;
            if (rootCell?.HasGroupHeader != true || snapshot.DraggedFan == null)
            {
                targets.Add(RootTarget(snapshot, root, rootIndex, rootIsSource));
                continue;
            }

            AddGroupTargets(snapshot, targets, root, rootCell, rootIndex, rootIsSource);
        }

        StableSort.ByAscending(targets, static slot => slot.Range.Top);
        return targets;
    }

    private static void AddGroupTargets(
        FanDragSnapshot snapshot,
        List<FanDragTarget> targets,
        FanDragSlot root,
        FanFlyoutCell rootCell,
        int rootIndex,
        bool rootIsSource)
    {
        FanDragPlacement rootPlacement = TopLevelPlacementForRootInsertion(snapshot, rootIndex);
        FanDragPlacement firstGroupPlacement = FanDragPlacement.IntoGroup(
            rootCell,
            AdjustGroupFanInsertionIndex(snapshot, rootCell, groupFanIndex: 0));
        targets.Add(new FanDragTarget(
            FanDragTargetKind.GroupHeader,
            FanDragRange.FromBounds(root.Top, root.GroupInsertionTop),
            rootPlacement,
            firstGroupPlacement,
            rootIsSource));

        List<FanDragFanSlot> fanSlots = GroupFanSlots(snapshot, rootCell, excludeDraggedFan: true);
        foreach (FanDragFanSlot fanSlot in fanSlots) targets.Add(GroupFanTarget(snapshot, rootCell, fanSlot));

        FanDragRange appendRange = GroupAppendRange(root, fanSlots);
        if (appendRange.Height <= 1) return;

        int appendIndex = AdjustGroupFanInsertionIndex(snapshot, rootCell, rootCell.Fans.Count);
        targets.Add(new FanDragTarget(
            FanDragTargetKind.GroupAppend,
            appendRange,
            FanDragPlacement.IntoGroup(rootCell, appendIndex),
            TopLevelPlacementForRootInsertion(snapshot, rootIndex + 1),
            IsSource: false));
    }

    private static FanDragTarget RootTarget(
        FanDragSnapshot snapshot,
        FanDragSlot root,
        int rootIndex,
        bool isSource) =>
        new(
            FanDragTargetKind.Root,
            FanDragRange.FromTopAndHeight(root.Top, root.Height),
            TopLevelPlacementForRootInsertion(snapshot, rootIndex),
            TopLevelPlacementForRootInsertion(snapshot, rootIndex + 1),
            isSource);

    private static FanDragTarget GroupFanTarget(
        FanDragSnapshot snapshot,
        FanFlyoutCell groupCell,
        FanDragFanSlot fanSlot) =>
        new(
            FanDragTargetKind.GroupFan,
            FanDragRange.FromBounds(fanSlot.Top, fanSlot.Top + fanSlot.Height),
            FanDragPlacement.IntoGroup(groupCell, AdjustGroupFanInsertionIndex(snapshot, groupCell, fanSlot.FanIndex)),
            FanDragPlacement.IntoGroup(groupCell,
                AdjustGroupFanInsertionIndex(snapshot, groupCell, fanSlot.FanIndex + 1)),
            ReferenceEquals(fanSlot.Fan, snapshot.DraggedFan));

    private static FanDragRange GroupAppendRange(FanDragSlot root, List<FanDragFanSlot> fanSlots)
    {
        double top = fanSlots.Count == 0
            ? root.GroupInsertionTop
            : Math.Max(root.GroupInsertionTop, fanSlots[^1].Top + fanSlots[^1].Height);
        double bottomExtension = fanSlots.Count == 0
            ? 0
            : Math.Max(val1: 1, fanSlots[^1].Height) * LastGroupFanDropExtensionRatio;
        return FanDragRange.FromBounds(top, root.GroupDropBottom + bottomExtension);
    }

    private static bool HasRootSource(FanDragSnapshot snapshot) =>
        snapshot is { DragSourceTopLevelIndex: >= 0, DragSourceTopLevelControl: not null };

    private static bool IsRootSource(FanDragSnapshot snapshot, int rootIndex) =>
        HasRootSource(snapshot) && rootIndex == snapshot.DragSourceTopLevelIndex;

    private static double SourceRootExtent(FanDragSnapshot snapshot) =>
        Math.Max(val1: 1, snapshot.DragSourceSlotHeight);

    private static double TopLevelPreviewExtent(FanDragSnapshot snapshot) =>
        Math.Max(
            val1: 1,
            snapshot.TopLevelPreviewSlotHeight > 0
                ? snapshot.TopLevelPreviewSlotHeight
                : snapshot.DragSourceSlotHeight);

    private static List<FanDragSlotOffset> OffsetRange(
        FanDragSnapshot snapshot,
        int start,
        int end,
        double offset)
    {
        int clampedStart = Math.Clamp(start, min: 0, snapshot.Slots.Count);
        int clampedEnd = Math.Clamp(end, clampedStart, snapshot.Slots.Count);
        if (clampedStart == clampedEnd || offset == 0) return [];

        List<FanDragSlotOffset> offsets = [];
        for (int i = clampedStart; i < clampedEnd; i++)
            offsets.Add(new FanDragSlotOffset(i, offset));
        return offsets;
    }

    private static FanDragPlacement
        TopLevelPlacementForRootInsertion(FanDragSnapshot snapshot, int rootInsertionIndex) =>
        FanDragPlacement.TopLevel(AdjustTopLevelInsertionIndex(snapshot, rootInsertionIndex));

    private static int AdjustTopLevelInsertionIndex(FanDragSnapshot snapshot, int rootInsertionIndex)
    {
        int insertion = rootInsertionIndex;
        if (snapshot is { DragSourceTopLevelControl: not null, DragSourceTopLevelIndex: >= 0 }
            && snapshot.DragSourceTopLevelIndex < insertion)
            insertion--;

        int max = snapshot.Slots.Count - (snapshot.DragSourceTopLevelControl != null ? 1 : 0);
        return Math.Clamp(insertion, min: 0, max);
    }

    private static int AdjustGroupFanInsertionIndex(
        FanDragSnapshot snapshot,
        FanFlyoutCell groupCell,
        int groupFanIndex)
    {
        int insertion = groupFanIndex;
        if (snapshot.DraggedFan != null && IsSameGroup(snapshot.DragSourceCell, groupCell))
        {
            int sourceFanIndex = IndexOfFan(groupCell, snapshot.DraggedFan);
            if (sourceFanIndex >= 0 && sourceFanIndex < insertion)
                insertion--;
        }

        int max = groupCell.Fans.Count;
        if (snapshot.DraggedFan != null && IndexOfFan(groupCell, snapshot.DraggedFan) >= 0)
            max--;
        return Math.Clamp(insertion, min: 0, Math.Max(val1: 0, max));
    }
}

internal enum FanDragTargetKind
{
    Root,
    GroupHeader,
    GroupFan,
    GroupAppend
}

internal enum FanDragTargetHit
{
    Before,
    Inside,
    After
}

internal sealed record FanDragTarget(
    FanDragTargetKind Kind,
    FanDragRange Range,
    FanDragPlacement PlacementBefore,
    FanDragPlacement PlacementAfter,
    bool IsSource)
{
    public FanDragTargetHit HitTest(
        FanDragSnapshot snapshot,
        FanDragBounds drag,
        double slotPassRatio)
    {
        if (Kind == FanDragTargetKind.GroupAppend)
            return Range.HitTestPoint(drag.PointerY);

        FanDragBounds comparison = Kind == FanDragTargetKind.GroupFan
            ? FanDragEngine.DragBoundsForHeight(snapshot, drag, snapshot.DragSourceFanSlotHeight)
            : drag;
        if (Range.IsAfter(comparison, slotPassRatio))
            return FanDragTargetHit.After;

        return Range.Overlaps(comparison) ? FanDragTargetHit.Inside : FanDragTargetHit.Before;
    }

    public IReadOnlyList<FanDragDebugMarker> DebugMarkers(
        FanDragSnapshot snapshot,
        FanDragBounds drag,
        double slotPassRatio)
    {
        if (Kind == FanDragTargetKind.GroupAppend)
        {
            return
            [
                new FanDragDebugMarker(Range.Top, PlacementBefore),
                new FanDragDebugMarker(Range.Bottom, PlacementAfter)
            ];
        }

        double height = Kind == FanDragTargetKind.GroupFan
            ? Math.Max(val1: 1, snapshot.DragSourceFanSlotHeight)
            : Math.Max(val1: 1, drag.Height);
        double pointerOffset = Kind == FanDragTargetKind.GroupFan
            ? Math.Clamp(snapshot.DragPointerOffsetRatio * height, min: 0.0, height)
            : Math.Clamp(drag.PointerY - drag.Top, min: 0.0, height);
        double threshold = Math.Min(height, Range.Height) * slotPassRatio;

        double enterY = drag.MovingDown
            ? Range.Top - (height - pointerOffset)
            : Range.Bottom + pointerOffset;
        double passY = drag.MovingDown
            ? Range.Top + threshold - (height - pointerOffset)
            : Range.Bottom - threshold + pointerOffset;

        return
        [
            new FanDragDebugMarker(enterY, PlacementBefore),
            new FanDragDebugMarker(passY, PlacementAfter)
        ];
    }
}

internal readonly record struct FanDragRange(double Top, double Bottom)
{
    public double Height => Math.Max(val1: 1, Bottom - Top);

    public static FanDragRange FromTopAndHeight(double top, double height) =>
        new(top, top + Math.Max(val1: 1, height));

    public static FanDragRange FromBounds(double top, double bottom) =>
        FromTopAndHeight(top, bottom - top);

    public FanDragTargetHit HitTestPoint(double y)
    {
        if (y > Bottom) return FanDragTargetHit.After;
        return y >= Top ? FanDragTargetHit.Inside : FanDragTargetHit.Before;
    }

    public bool Overlaps(FanDragBounds bounds) =>
        Math.Min(bounds.Bottom, Bottom) > Math.Max(bounds.Top, Top);

    public bool IsAfter(FanDragBounds bounds, double passRatio)
    {
        double threshold = Math.Min(bounds.Height, Height) * passRatio;
        return bounds.MovingDown
            ? bounds.Bottom - Top >= threshold
            : Bottom - bounds.Top < threshold;
    }
}

internal sealed record FanDragSnapshot(
    IReadOnlyList<FanDragSlot> Slots,
    IReadOnlyList<FanDragFanSlot> FanSlots,
    Fan? DraggedFan,
    FanFlyoutCell? DragSourceCell,
    Control? DragSourceTopLevelControl,
    int DragSourceTopLevelIndex,
    double DragSourceSlotHeight,
    double DragSourceFanSlotHeight,
    double DragPlacementSourceHeight,
    double DragPointerOffsetRatio)
{
    public double TopLevelPreviewSlotHeight { get; init; }

    public string ToCompactString()
    {
        string dragged = DraggedFan?.DisplayName ?? "<none>";
        return string.Create(CultureInfo.InvariantCulture,
            $"slots={Slots.Count};fanSlots={FanSlots.Count};dragged={dragged};sourceTop={DragSourceTopLevelIndex};sourceSlot={DragSourceSlotHeight:0.##};sourceFanSlot={DragSourceFanSlotHeight:0.##};topLevelPreviewSlot={TopLevelPreviewSlotHeight:0.##};ratio={DragPointerOffsetRatio:0.###}");
    }
}

internal sealed record FanDragEvaluation(
    FanDragSnapshot Snapshot,
    FanDragBounds Bounds,
    FanDragPlacement Placement,
    FanDragPreviewPlan Preview)
{
    public string ToCompactString()
    {
        StringBuilder builder = new();
        builder.Append(Snapshot.ToCompactString());
        builder.Append(";drag=");
        builder.Append(Bounds.ToCompactString());
        builder.Append(";placement=");
        builder.Append(Placement.ToCompactString());
        builder.Append(";preview=");
        builder.Append(Preview.ToCompactString());
        return builder.ToString();
    }
}

internal sealed record FanDragTrace(IReadOnlyList<FanDragTraceFrame> Frames)
{
    public string ToCompactString() => string.Join(Environment.NewLine,
        Frames.Select(frame => frame.ToCompactString()));
}

internal sealed record FanDragTraceFrame(int Index, FanDragEvaluation Evaluation)
{
    public string ToCompactString() => $"{Index}: {Evaluation.ToCompactString()}";
}

internal readonly record struct FanDragDebugMarker(double Y, FanDragPlacement Placement);

internal sealed record FanDragPreviewPlan(
    IReadOnlyList<FanDragSlotOffset> TopLevelOffsets,
    IReadOnlyList<FanDragFanSlotOffset> GroupFanOffsets,
    FanFlyoutCell? GroupDropPreviewCell,
    int GroupDropPreviewFanIndex,
    bool GroupDropPreviewExpandsUpward,
    bool RetainsTopLevelPreviewSlot)
{
    public string ToCompactString()
    {
        string offsets = TopLevelOffsets.Count == 0
            ? "none"
            : string.Join(separator: ",", TopLevelOffsets.Select(offset =>
                string.Create(CultureInfo.InvariantCulture, $"{offset.Index}:{offset.Offset:0.##}")));
        string fanOffsets = GroupFanOffsets.Count == 0
            ? "none"
            : string.Join(separator: ",", GroupFanOffsets.Select(offset =>
                string.Create(CultureInfo.InvariantCulture, $"{offset.Fan.DisplayName}:{offset.Offset:0.##}")));
        string group = GroupDropPreviewCell?.GroupName ?? "<none>";
        string expansion = GroupDropPreviewExpandsUpward ? "up" : "down";
        string rootSlot = RetainsTopLevelPreviewSlot ? "retained" : "closed";
        return
            $"offsets={offsets};fanOffsets={fanOffsets};groupPreview={group}@{GroupDropPreviewFanIndex}:{expansion};rootSlot={rootSlot}";
    }
}

internal readonly record struct FanDragSlotOffset(int Index, double Offset);

internal readonly record struct FanDragFanSlotOffset(Fan Fan, double Offset);

internal enum FanDragPlacementKind
{
    None,
    TopLevel,
    IntoGroup
}

internal enum FanDragGhostStyle
{
    None,
    TopLevelFan,
    GroupedFan,
    Group,
    Probe
}

internal readonly record struct FanDragPlacement(
    FanDragPlacementKind Kind,
    int TopLevelIndex,
    FanFlyoutCell? GroupCell,
    int GroupFanIndex)
{
    public static FanDragPlacement None =>
        new(FanDragPlacementKind.None, TopLevelIndex: 0, GroupCell: null, GroupFanIndex: 0);

    public static FanDragPlacement TopLevel(int index) =>
        new(FanDragPlacementKind.TopLevel, index, GroupCell: null, GroupFanIndex: 0);

    public static FanDragPlacement IntoGroup(FanFlyoutCell groupCell, int groupFanIndex) =>
        new(FanDragPlacementKind.IntoGroup, TopLevelIndex: 0, groupCell, groupFanIndex);

    public string ToCompactString()
    {
        return Kind switch
        {
            FanDragPlacementKind.TopLevel => string.Create(CultureInfo.InvariantCulture, $"top[{TopLevelIndex}]"),
            FanDragPlacementKind.IntoGroup => $"group[{GroupCell?.GroupName ?? "<none>"}:{GroupFanIndex}]",
            _ => "none"
        };
    }
}

internal sealed record FanDragSlot(
    FanFlyoutCell? Cell,
    Control Visual,
    double Top,
    double Height,
    double SlotHeight,
    double GroupInsertionTop,
    double GroupDropBottom,
    ProbeCard? ProbeCard = null);

internal sealed record FanDragFanSlot(
    FanFlyoutCell Cell,
    Fan Fan,
    Control Visual,
    double Top,
    double Height,
    int FanIndex);

internal readonly record struct FanDragBounds(
    double Top,
    double Bottom,
    double Height,
    double Midpoint,
    double PointerY,
    bool MovingDown)
{
    public string ToCompactString() => string.Create(CultureInfo.InvariantCulture,
        $"top={Top:0.##},bottom={Bottom:0.##},height={Height:0.##},mid={Midpoint:0.##},pointer={PointerY:0.##},down={MovingDown}");
}
