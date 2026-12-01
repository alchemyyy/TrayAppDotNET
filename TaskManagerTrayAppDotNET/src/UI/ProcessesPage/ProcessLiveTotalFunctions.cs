namespace TaskManagerTrayAppDotNET.UI.ProcessesPage;

internal readonly record struct ProcessLiveTotalValue(
    bool HasValue,
    long EncodedValue);

/// <summary>
/// Aggregates one supported numeric column over the included rows without allocating in the snapshot update path.
/// </summary>
internal static class ProcessLiveTotalFunctions
{
    public static ProcessLiveTotalValue Calculate(
        ProcessSnapshotBuffer snapshot,
        ReadOnlySpan<bool> includedRows,
        ProcessTableColumnKind column)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (includedRows.Length > snapshot.Count)
            throw new ArgumentOutOfRangeException(nameof(includedRows));
        if (!ProcessColumnSettings.SupportsLiveTotal(column))
            throw new ArgumentOutOfRangeException(nameof(column), message: "The column has no live total.");

        ProcessDataSchema? schema = snapshot.Schema;
        if (schema == null || schema.GetDynamicNumericSlot(column) < 0)
            return default;

        return column switch
        {
            ProcessTableColumnKind.CPU
                or ProcessTableColumnKind.Disk
                or ProcessTableColumnKind.DiskRead
                or ProcessTableColumnKind.DiskWrite
                or ProcessTableColumnKind.Network
                or ProcessTableColumnKind.GPU
                or ProcessTableColumnKind.NPU
                or ProcessTableColumnKind.CPUUtility => CalculateDouble(snapshot, includedRows, column),
            // The busiest thread of any listed process is the system's busiest thread; a sum could pass 100 %
            ProcessTableColumnKind.CPUSingle => CalculateDoubleMaximum(snapshot, includedRows, column),
            ProcessTableColumnKind.Cycle
                or ProcessTableColumnKind.IOReads
                or ProcessTableColumnKind.IOWrites
                or ProcessTableColumnKind.IOOther
                or ProcessTableColumnKind.IOReadBytes
                or ProcessTableColumnKind.IOWriteBytes
                or ProcessTableColumnKind.IOOtherBytes => CalculateUnsigned(snapshot, includedRows, column),
            _ => CalculateSigned(snapshot, includedRows, column)
        };
    }

    private static ProcessLiveTotalValue CalculateDouble(
        ProcessSnapshotBuffer snapshot,
        ReadOnlySpan<bool> includedRows,
        ProcessTableColumnKind column)
    {
        double total = 0;
        bool hasValue = false;
        bool excludesIdleProcess = column is ProcessTableColumnKind.CPU
            or ProcessTableColumnKind.CPUUtility;
        for (int rowIndex = 0; rowIndex < includedRows.Length; rowIndex++)
        {
            if (!includedRows[rowIndex]) continue;

            double value = BitConverter.Int64BitsToDouble(snapshot.GetDynamicNumeric(rowIndex, column));
            if (!double.IsFinite(value) || value < 0) continue;

            hasValue = true;
            ProcessStaticData? row = snapshot.StaticRows[rowIndex];
            if (excludesIdleProcess && row?.ProcessID == 0) continue;
            total += value;
            if (double.IsPositiveInfinity(total)) total = double.MaxValue;
        }

        return new ProcessLiveTotalValue(
            hasValue,
            BitConverter.DoubleToInt64Bits(total));
    }

    /// <summary>Returns the highest valid value of the included rows, leaving out the Idle process.</summary>
    private static ProcessLiveTotalValue CalculateDoubleMaximum(
        ProcessSnapshotBuffer snapshot,
        ReadOnlySpan<bool> includedRows,
        ProcessTableColumnKind column)
    {
        double maximum = 0;
        bool hasValue = false;
        for (int rowIndex = 0; rowIndex < includedRows.Length; rowIndex++)
        {
            if (!includedRows[rowIndex]) continue;

            double value = BitConverter.Int64BitsToDouble(snapshot.GetDynamicNumeric(rowIndex, column));
            if (!double.IsFinite(value) || value < 0) continue;

            hasValue = true;
            if (snapshot.StaticRows[rowIndex]?.ProcessID == 0) continue;
            if (value > maximum) maximum = value;
        }

        return new ProcessLiveTotalValue(
            hasValue,
            BitConverter.DoubleToInt64Bits(maximum));
    }

    private static ProcessLiveTotalValue CalculateUnsigned(
        ProcessSnapshotBuffer snapshot,
        ReadOnlySpan<bool> includedRows,
        ProcessTableColumnKind column)
    {
        ulong total = 0;
        bool hasValue = false;
        for (int rowIndex = 0; rowIndex < includedRows.Length; rowIndex++)
        {
            if (!includedRows[rowIndex]) continue;

            hasValue = true;
            ulong value = unchecked((ulong)snapshot.GetDynamicNumeric(rowIndex, column));
            total = value > ulong.MaxValue - total
                ? ulong.MaxValue
                : total + value;
        }

        return new ProcessLiveTotalValue(
            hasValue,
            EncodedValue: unchecked((long)total));
    }

    private static ProcessLiveTotalValue CalculateSigned(
        ProcessSnapshotBuffer snapshot,
        ReadOnlySpan<bool> includedRows,
        ProcessTableColumnKind column)
    {
        long total = 0;
        bool hasValue = false;
        bool ignoresNegativeValues = ProcessColumnSettings.IsMemoryColumn(column)
                                     && column != ProcessTableColumnKind.WorkingSetDelta;
        for (int rowIndex = 0; rowIndex < includedRows.Length; rowIndex++)
        {
            if (!includedRows[rowIndex]) continue;

            long value = snapshot.GetDynamicNumeric(rowIndex, column);
            if (ignoresNegativeValues && value < 0) continue;

            hasValue = true;
            total = SaturatingAdd(total, value);
        }

        return new ProcessLiveTotalValue(hasValue, total);
    }

    private static long SaturatingAdd(long left, long right)
    {
        if (right > 0 && left > long.MaxValue - right) return long.MaxValue;
        if (right < 0 && left < long.MinValue - right) return long.MinValue;
        return left + right;
    }
}
