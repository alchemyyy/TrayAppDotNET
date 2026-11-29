using System.Globalization;

namespace TaskManagerTrayAppDotNET.UI;

internal enum TaskManagerTableAlignment : byte
{
    Left,
    Right
}

internal enum TaskManagerTableSortValueKind : byte
{
    Empty,
    Text,
    Signed,
    Unsigned,
    Decimal
}

/// <summary>Provides a typed value for deterministic table sorting without parsing display text.</summary>
internal readonly record struct TaskManagerTableSortValue : IComparable<TaskManagerTableSortValue>
{
    private TaskManagerTableSortValue(
        TaskManagerTableSortValueKind kind,
        string? text,
        long signed,
        ulong unsigned,
        double decimalValue)
    {
        Kind = kind;
        Text = text;
        Signed = signed;
        Unsigned = unsigned;
        Decimal = decimalValue;
    }

    public TaskManagerTableSortValueKind Kind { get; }
    public string? Text { get; }
    public long Signed { get; }
    public ulong Unsigned { get; }
    public double Decimal { get; }

    public static TaskManagerTableSortValue Empty => default;

    public static TaskManagerTableSortValue FromText(string? value) =>
        new(TaskManagerTableSortValueKind.Text, value ?? string.Empty, signed: 0, unsigned: 0, decimalValue: 0);

    public static TaskManagerTableSortValue FromSigned(long value) =>
        new(TaskManagerTableSortValueKind.Signed, text: null, value, unsigned: 0, decimalValue: 0);

    public static TaskManagerTableSortValue FromUnsigned(ulong value) =>
        new(TaskManagerTableSortValueKind.Unsigned, text: null, signed: 0, value, decimalValue: 0);

    public static TaskManagerTableSortValue FromDecimal(double value) =>
        double.IsFinite(value)
            ? new TaskManagerTableSortValue(TaskManagerTableSortValueKind.Decimal, text: null, signed: 0, unsigned: 0,
                value)
            : default;

    public int CompareTo(TaskManagerTableSortValue other)
    {
        if (Kind == TaskManagerTableSortValueKind.Empty)
            return other.Kind == TaskManagerTableSortValueKind.Empty ? 0 : 1;
        if (other.Kind == TaskManagerTableSortValueKind.Empty) return -1;

        if (Kind == other.Kind)
        {
            return Kind switch
            {
                TaskManagerTableSortValueKind.Text => CultureInfo.CurrentCulture.CompareInfo.Compare(
                    Text,
                    other.Text,
                    CompareOptions.IgnoreCase),
                TaskManagerTableSortValueKind.Signed => Signed.CompareTo(other.Signed),
                TaskManagerTableSortValueKind.Unsigned => Unsigned.CompareTo(other.Unsigned),
                TaskManagerTableSortValueKind.Decimal => Decimal.CompareTo(other.Decimal),
                _ => 0
            };
        }

        if (TryGetDecimal(this, out double left) && TryGetDecimal(other, out double right))
            return left.CompareTo(right);

        return Kind.CompareTo(other.Kind);
    }

    private static bool TryGetDecimal(TaskManagerTableSortValue value, out double result)
    {
        switch (value.Kind)
        {
            case TaskManagerTableSortValueKind.Signed:
                result = value.Signed;
                return true;
            case TaskManagerTableSortValueKind.Unsigned:
                result = value.Unsigned;
                return true;
            case TaskManagerTableSortValueKind.Decimal:
                result = value.Decimal;
                return true;
            default:
                result = 0;
                return false;
        }
    }
}

/// <summary>Contains display text and its independent typed sort value.</summary>
internal readonly record struct TaskManagerTableCell(
    string Text,
    TaskManagerTableSortValue SortValue)
{
    public static TaskManagerTableCell TextCell(string? value)
    {
        string display = value ?? string.Empty;
        return new TaskManagerTableCell(display, TaskManagerTableSortValue.FromText(display));
    }

    public static TaskManagerTableCell SignedCell(string display, long value) =>
        new(display, TaskManagerTableSortValue.FromSigned(value));

    public static TaskManagerTableCell UnsignedCell(string display, ulong value) =>
        new(display, TaskManagerTableSortValue.FromUnsigned(value));

    public static TaskManagerTableCell DecimalCell(string display, double value) =>
        new(display, TaskManagerTableSortValue.FromDecimal(value));

    public static TaskManagerTableCell Empty => new(string.Empty, TaskManagerTableSortValue.Empty);
}

/// <summary>Defines one generic Task Manager table column.</summary>
/// <param name="SearchValueKind">
/// How search expressions compare the column's numbers; cells keep their raw value as the sort value, and
/// <see cref="UI.SearchValueKind.BitRate"/> cells hold bytes per second, which search reads as bits.
/// </param>
internal readonly record struct TaskManagerTableColumn(
    string Key,
    string Title,
    double Width,
    TaskManagerTableAlignment Alignment = TaskManagerTableAlignment.Left,
    bool SortDescendingByDefault = false,
    SearchValueKind SearchValueKind = SearchValueKind.Text);

/// <summary>Defines the stable row identity, hierarchy, cells, icon source, and caller-owned tag.</summary>
internal sealed class TaskManagerTableRow
{
    public required string Key { get; init; }
    public string? ParentKey { get; init; }
    public required TaskManagerTableCell[] Cells { get; init; }
    public ProcessIconSource IconSource { get; init; }
    public object? Tag { get; init; }
    public bool IsGroup { get; init; }
    public bool IsEnabled { get; init; } = true;
}

/// <summary>Validates and owns the immutable column catalog used by one table page.</summary>
internal sealed class TaskManagerTableSchema
{
    public TaskManagerTableSchema(
        IReadOnlyList<TaskManagerTableColumn> columns,
        double minimumColumnWidth)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
            throw new ArgumentException(message: "A table requires at least one column.", nameof(columns));
        if (!double.IsFinite(minimumColumnWidth) || minimumColumnWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minimumColumnWidth),
                message: "Minimum column width must be positive.");
        }

        MinimumColumnWidth = minimumColumnWidth;
        Columns = new TaskManagerTableColumn[columns.Count];
        SearchColumn[] searchColumns = new SearchColumn[columns.Count];
        int[] searchColumnIDs = new int[columns.Count];
        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
        for (int columnIndex = 0; columnIndex < columns.Count; columnIndex++)
        {
            TaskManagerTableColumn column = columns[columnIndex];
            if (string.IsNullOrWhiteSpace(column.Key))
                throw new ArgumentException(message: "Column keys cannot be empty.", nameof(columns));
            if (string.IsNullOrWhiteSpace(column.Title))
                throw new ArgumentException(message: "Column titles cannot be empty.", nameof(columns));
            if (!double.IsFinite(column.Width) || column.Width <= 0)
                throw new ArgumentOutOfRangeException(nameof(columns), message: "Column widths must be positive.");
            if (!keys.Add(column.Key))
                throw new ArgumentException($"Duplicate table column key '{column.Key}'.", nameof(columns));

            Columns[columnIndex] = column with { Width = Math.Max(minimumColumnWidth, column.Width) };
            searchColumns[columnIndex] = new SearchColumn(columnIndex, column.Title, column.Key, column.SearchValueKind);
            searchColumnIDs[columnIndex] = columnIndex;
        }

        // Plain search text matches any column; column IDs are column indexes
        SearchCatalog = new SearchColumnCatalog(searchColumns, searchColumnIDs);
        ResolveSearchValue = GetSearchValue;
    }

    public TaskManagerTableColumn[] Columns { get; }
    public double MinimumColumnWidth { get; }
    public SearchColumnCatalog SearchCatalog { get; }
    public SearchValueResolver<TaskManagerTableRow> ResolveSearchValue { get; }

    private SearchColumnValue GetSearchValue(TaskManagerTableRow row, int column)
    {
        TaskManagerTableCell cell = row.Cells[column];
        TaskManagerTableSortValue sortValue = cell.SortValue;
        double numericValue;
        switch (sortValue.Kind)
        {
            case TaskManagerTableSortValueKind.Signed:
                numericValue = sortValue.Signed;
                break;
            case TaskManagerTableSortValueKind.Unsigned:
                numericValue = sortValue.Unsigned;
                break;
            case TaskManagerTableSortValueKind.Decimal:
                numericValue = sortValue.Decimal;
                break;
            default:
                return SearchColumnValue.TextOnly(cell.Text);
        }

        if (Columns[column].SearchValueKind == SearchValueKind.BitRate) numericValue *= 8;
        return SearchColumnValue.Numeric(cell.Text, numericValue);
    }
}

/// <summary>Builds the sorted, filtered, and expanded flat projection rendered by a table.</summary>
internal static class TaskManagerTableProjection
{
    public static List<TaskManagerTableRow> Build(
        IReadOnlyList<TaskManagerTableRow> sourceRows,
        int columnCount,
        int sortColumnIndex,
        bool sortDescending,
        IReadOnlySet<string> collapsedGroupKeys,
        SearchQuery filterQuery,
        SearchValueResolver<TaskManagerTableRow> resolveSearchValue)
    {
        ArgumentNullException.ThrowIfNull(sourceRows);
        List<TaskManagerTableRow> projectedRows = new(sourceRows.Count);
        Build(
            sourceRows,
            columnCount,
            sortColumnIndex,
            sortDescending,
            collapsedGroupKeys,
            filterQuery,
            resolveSearchValue,
            new TaskManagerTableProjectionBuffer(),
            projectedRows);
        return projectedRows;
    }

    /// <summary>Builds the projection into <paramref name="projectedRows"/> using reusable working storage.</summary>
    internal static void Build(
        IReadOnlyList<TaskManagerTableRow> sourceRows,
        int columnCount,
        int sortColumnIndex,
        bool sortDescending,
        IReadOnlySet<string> collapsedGroupKeys,
        SearchQuery filterQuery,
        SearchValueResolver<TaskManagerTableRow> resolveSearchValue,
        TaskManagerTableProjectionBuffer buffer,
        List<TaskManagerTableRow> projectedRows)
    {
        ArgumentNullException.ThrowIfNull(sourceRows);
        ArgumentNullException.ThrowIfNull(collapsedGroupKeys);
        ArgumentNullException.ThrowIfNull(filterQuery);
        ArgumentNullException.ThrowIfNull(resolveSearchValue);
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(projectedRows);
        if (columnCount <= 0) throw new ArgumentOutOfRangeException(nameof(columnCount));
        if ((uint)sortColumnIndex >= (uint)columnCount)
            throw new ArgumentOutOfRangeException(nameof(sortColumnIndex));

        buffer.Reset();
        Dictionary<string, List<TaskManagerTableRow>> childrenByParent = buffer.ChildrenByParent;
        List<TaskManagerTableRow> rootRows = buffer.RootRows;
        HashSet<string> rowKeys = buffer.RowKeys;
        for (int rowIndex = 0; rowIndex < sourceRows.Count; rowIndex++)
        {
            TaskManagerTableRow row = sourceRows[rowIndex];
            ValidateRow(row, columnCount, rowKeys);
            if (row.ParentKey == null)
            {
                rootRows.Add(row);
                continue;
            }

            if (!childrenByParent.TryGetValue(row.ParentKey, out List<TaskManagerTableRow>? children))
            {
                children = buffer.RentChildList();
                childrenByParent.Add(row.ParentKey, children);
            }

            children.Add(row);
        }

        Comparison<TaskManagerTableRow> comparison = buffer.SetSort(sortColumnIndex, sortDescending);
        rootRows.Sort(comparison);
        foreach (List<TaskManagerTableRow> children in childrenByParent.Values)
            children.Sort(comparison);

        projectedRows.Clear();
        projectedRows.EnsureCapacity(sourceRows.Count);
        for (int rootIndex = 0; rootIndex < rootRows.Count; rootIndex++)
        {
            TaskManagerTableRow root = rootRows[rootIndex];
            childrenByParent.TryGetValue(root.Key, out List<TaskManagerTableRow>? children);
            bool rootMatches = filterQuery.Matches(root, resolveSearchValue);
            bool hasMatchingChild = false;
            if (!rootMatches && children != null)
            {
                for (int childIndex = 0; childIndex < children.Count; childIndex++)
                {
                    if (!filterQuery.Matches(children[childIndex], resolveSearchValue)) continue;
                    hasMatchingChild = true;
                    break;
                }
            }

            if (!rootMatches && !hasMatchingChild) continue;

            projectedRows.Add(root);
            if (children == null || collapsedGroupKeys.Contains(root.Key)) continue;
            for (int childIndex = 0; childIndex < children.Count; childIndex++)
            {
                TaskManagerTableRow child = children[childIndex];
                if (!rootMatches && !filterQuery.Matches(child, resolveSearchValue)) continue;
                projectedRows.Add(child);
            }
        }

        buffer.Reset();
    }

    private static void ValidateRow(
        TaskManagerTableRow row,
        int columnCount,
        HashSet<string> rowKeys)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (string.IsNullOrWhiteSpace(row.Key))
            throw new ArgumentException(message: "Table row keys cannot be empty.", nameof(row));
        if (!rowKeys.Add(row.Key))
            throw new ArgumentException($"Duplicate table row key '{row.Key}'.", nameof(row));
        if (row.Cells == null || row.Cells.Length != columnCount)
        {
            throw new ArgumentException(
                $"Table row '{row.Key}' has {row.Cells?.Length ?? 0} cells; expected {columnCount}.",
                nameof(row));
        }
    }
}

/// <summary>Holds the working collections one table reuses across repeated projections.</summary>
internal sealed class TaskManagerTableProjectionBuffer
{
    private readonly List<List<TaskManagerTableRow>> _spareChildLists = [];
    private readonly Comparison<TaskManagerTableRow> _comparison;
    private int _sortColumnIndex;
    private bool _sortDescending;

    public TaskManagerTableProjectionBuffer() => _comparison = Compare;

    internal Dictionary<string, List<TaskManagerTableRow>> ChildrenByParent { get; } = new(StringComparer.Ordinal);
    internal List<TaskManagerTableRow> RootRows { get; } = [];
    internal HashSet<string> RowKeys { get; } = new(StringComparer.Ordinal);

    internal List<TaskManagerTableRow> RentChildList()
    {
        int lastIndex = _spareChildLists.Count - 1;
        if (lastIndex < 0) return [];

        List<TaskManagerTableRow> children = _spareChildLists[lastIndex];
        _spareChildLists.RemoveAt(lastIndex);
        return children;
    }

    internal Comparison<TaskManagerTableRow> SetSort(int sortColumnIndex, bool sortDescending)
    {
        _sortColumnIndex = sortColumnIndex;
        _sortDescending = sortDescending;
        return _comparison;
    }

    /// <summary>Returns child lists for reuse and releases every row reference.</summary>
    internal void Reset()
    {
        foreach (List<TaskManagerTableRow> children in ChildrenByParent.Values)
        {
            children.Clear();
            _spareChildLists.Add(children);
        }

        ChildrenByParent.Clear();
        RootRows.Clear();
        RowKeys.Clear();
    }

    private int Compare(TaskManagerTableRow left, TaskManagerTableRow right)
    {
        int valueComparison = left.Cells[_sortColumnIndex].SortValue.CompareTo(
            right.Cells[_sortColumnIndex].SortValue);
        if (valueComparison == 0)
        {
            valueComparison = CultureInfo.CurrentCulture.CompareInfo.Compare(
                left.Key,
                right.Key,
                CompareOptions.IgnoreCase);
        }

        return _sortDescending ? -valueComparison : valueComparison;
    }
}
