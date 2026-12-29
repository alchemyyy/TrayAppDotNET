namespace FanControlTrayAppDotNET.UI.Flyout;

/// <summary>Describes a prospective fan-cell arrangement without creating a subscribed live cell.</summary>
internal sealed record FanDragCellArrangement(FanGroup? GroupSettings, IReadOnlyList<Fan> Fans)
{
    public string? GroupName => GroupSettings?.Name;

    public bool HasGroupHeader => GroupName != null;

    public static FanDragCellArrangement FromCell(FanFlyoutCell cell) =>
        new(cell.GroupSettings, [.. cell.Fans]);
}

/// <summary>Insertion index after removing the source, either in the card stack or in a group.</summary>
internal readonly record struct FanDragPlacement(int Index, FanFlyoutCell? Group = null);

internal readonly record struct FanDragRow(double Top, double Height);

internal readonly record struct FanDragSlot(double Top, double Height, FanFlyoutCell? Group = null, double GroupInsertionTop = 0)
{
    public IReadOnlyList<FanDragRow> Rows { get; init; } = [];
}

internal readonly record struct FanDragBoundary(double Y, FanDragPlacement After);

/// <summary>Maps pointer positions in the original flyout to insertion slots for one drag.</summary>
internal sealed class FanDragEngine
{
    private const double SlotPassRatio = 0.62;
    private readonly List<FanDragBoundary> _boundaries = [];

    public FanDragPlacement Source { get; }
    public double SourceHeight { get; }
    public double GrabRatio { get; }
    public IReadOnlyList<FanDragBoundary> Boundaries => _boundaries;

    public FanDragEngine(
        IReadOnlyList<FanDragSlot> slots,
        int sourceIndex,
        Fan? draggedFan,
        double pressY,
        double groupedFanHeight)
    {
        FanDragSlot source = slots[sourceIndex];
        int sourceRow = draggedFan == null ? -1 : source.Group?.Fans.IndexOf(draggedFan) ?? -1;
        Source = sourceRow < 0 ? new(sourceIndex) : new(sourceRow, source.Group);
        FanDragRow origin = sourceRow < 0 ? new(source.Top, source.Height) : source.Rows[sourceRow];
        SourceHeight = origin.Height;
        GrabRatio = Math.Clamp((pressY - origin.Top) / origin.Height, 0, 1);

        int sourceBoundary = 0;
        int rootIndex = 0;
        for (int index = 0; index < slots.Count; index++)
        {
            if (index == sourceIndex && sourceRow < 0)
            {
                sourceBoundary = _boundaries.Count;
                continue;
            }

            FanDragSlot slot = slots[index];
            FanDragPlacement afterCard = new(++rootIndex);
            if (draggedFan == null || slot.Group == null)
            {
                AddBoundary(slot.Top, slot.Height, SourceHeight, index < sourceIndex, afterCard);
                continue;
            }

            // Collapsed groups have a single append target, not one invisible stop per fan
            int insertion = slot.Rows.Count == 0 ? slot.Group.Fans.Count : 0;
            AddBoundary(slot.Top, slot.GroupInsertionTop - slot.Top, SourceHeight, index <= sourceIndex,
                new FanDragPlacement(insertion, slot.Group));
            for (int rowIndex = 0; rowIndex < slot.Rows.Count; rowIndex++)
            {
                if (index == sourceIndex && rowIndex == sourceRow)
                {
                    sourceBoundary = _boundaries.Count;
                    continue;
                }

                FanDragRow row = slot.Rows[rowIndex];
                bool above = index < sourceIndex || (index == sourceIndex && rowIndex < sourceRow);
                AddBoundary(row.Top, row.Height, groupedFanHeight, above, new FanDragPlacement(++insertion, slot.Group));
            }

            double extension = slot.Rows.Count == 0 ? 0 : slot.Rows[^1].Height / 2;
            _boundaries.Add(new FanDragBoundary(slot.Top + slot.Height + extension, afterCard));
        }

        // A group's append zone can overlap the next header or even the press itself.
        // Work outwards from the grab so every insertion gets at least half a compact row of pointer travel.
        if (draggedFan == null) return;
        double separation = Math.Min(groupedFanHeight, SourceHeight) / 2;
        double previous = pressY;
        for (int index = sourceBoundary; index < _boundaries.Count; index++)
        {
            FanDragBoundary boundary = _boundaries[index];
            previous = Math.Max(boundary.Y, previous + separation);
            _boundaries[index] = boundary with { Y = previous };
        }

        previous = pressY;
        for (int index = sourceBoundary - 1; index >= 0; index--)
        {
            FanDragBoundary boundary = _boundaries[index];
            previous = Math.Min(boundary.Y, previous - separation);
            _boundaries[index] = boundary with { Y = previous };
        }
    }

    /// <summary>Crossing back over a boundary undoes exactly the same move, regardless of intervening frames.</summary>
    public FanDragPlacement Resolve(double pointerY)
    {
        FanDragPlacement placement = new(0);
        foreach (FanDragBoundary boundary in _boundaries)
        {
            if (pointerY <= boundary.Y) break;
            placement = boundary.After;
        }

        return placement;
    }

    private void AddBoundary(double top, double height, double dragHeight, bool above, FanDragPlacement after)
    {
        // The leading edge faces away from the source, not in the direction of the latest mouse event
        double edgeOffset = above ? GrabRatio * dragHeight : (GrabRatio - 1) * dragHeight;
        double pass = above ? 1 - SlotPassRatio : SlotPassRatio;
        _boundaries.Add(new FanDragBoundary(top + height * pass + edgeOffset, after));
    }
}

