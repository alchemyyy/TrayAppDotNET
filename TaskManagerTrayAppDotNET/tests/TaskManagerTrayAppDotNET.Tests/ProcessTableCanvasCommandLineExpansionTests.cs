using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.Services;
using TaskManagerTrayAppDotNET.UI;
using TaskManagerTrayAppDotNET.UI.ProcessesPage;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

/// <summary>Covers where a double-clicked Command line cell expands to and how a left press on it restores it.</summary>
[Collection(ProcessTableCanvasSemanticGroupTestCollection.CollectionName)]
public sealed class ProcessTableCanvasCommandLineExpansionTests
{
    private const double ColumnWidth = 100;

    [Theory]
    // Command line beyond the second column fills from the second column through the last
    [InlineData(new[] { "Name", "PID", "CommandLine", "Status" }, true, 100d, 400d)]
    // Command line as the second column expands rightwards only
    [InlineData(new[] { "Name", "CommandLine", "PID" }, true, 100d, 300d)]
    // Command line as the first column expands rightwards through the last column
    [InlineData(new[] { "CommandLine", "Name", "PID" }, true, 0d, 300d)]
    // Command line already spans everything beside the first column
    [InlineData(new[] { "Name", "CommandLine" }, false, 0d, 0d)]
    // Command line is the only column
    [InlineData(new[] { "CommandLine" }, false, 0d, 0d)]
    public void ExpansionFillsTheTableBesideTheFirstColumn(
        string[] columnKinds,
        bool expands,
        double expectedLeft,
        double expectedRight)
    {
        ProcessTableColumn[] columns = new ProcessTableColumn[columnKinds.Length];
        for (int columnIndex = 0; columnIndex < columns.Length; columnIndex++)
        {
            ProcessTableColumnKind kind = columnKinds[columnIndex] switch
            {
                "Name" => ProcessTableColumnKind.Name,
                "PID" => ProcessTableColumnKind.ProcessID,
                "Status" => ProcessTableColumnKind.Status,
                _ => ProcessTableColumnKind.CommandLine
            };
            columns[columnIndex] = new ProcessTableColumn(
                kind,
                columnKinds[columnIndex],
                columnIndex * ColumnWidth,
                ColumnWidth,
                ProcessTableColumnAlignment.Left);
        }

        int commandLineIndex = Array.FindIndex(columns, static column => column.Kind == ProcessTableColumnKind.CommandLine);
        object[] arguments = [columns, commandLineIndex, 0d, 0d];
        bool result = (bool)typeof(ProcessTableCanvas)
            .GetMethod("TryGetCommandLineExpansionSpan", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(obj: null, arguments)!;

        Assert.Equal(expands, result);
        if (!expands) return;

        Assert.Equal(expectedLeft, (double)arguments[2]);
        Assert.Equal(expectedRight, (double)arguments[3]);
    }

    [Fact]
    public void LeftPressOnTheExpandedCellOnlyRestoresTheRow() => AvaloniaTestHost.RunWithFluentTheme(static () =>
    {
        using ProcessIconService processIconService = new();
        List<ProcessColumnSetting> columnSettings = ProcessColumnSettings.CreateDefault();
        foreach (ProcessColumnSetting setting in columnSettings)
        {
            setting.Visible = setting.Column is ProcessTableColumnKind.Name
                or ProcessTableColumnKind.ProcessID
                or ProcessTableColumnKind.CommandLine;
        }

        ProcessDataSchema schema = ProcessDataSchema.Create(columnSettings, ProcessTableColumnKind.Name);
        using ProcessTableCanvas canvas = new(
            processIconService,
            schema,
            columnSettings,
            enableLiveColumnResizing: false,
            ProcessTreeDefaultState.Expanded,
            expandSemanticSectionsByDefault: true,
            useRootProcessForSemanticGroups: false,
            useRootProcessForSemanticSubgroups: false,
            groupWindowsProcesses: false,
            AppSettings.GridFontSizeDefault,
            TaskManagerGridFontWeight.Normal,
            AppSettings.GridRowSpacingDefault,
            TestPalettes.Default(),
            new TaskManagerWindowResources(),
            isLightTheme: false);
        ProcessSnapshotBuffer snapshot = GetField<ProcessSnapshotBuffer>(canvas, "_sourceSnapshot");
        ProcessInstanceKey first = new(10, 100);
        ProcessInstanceKey second = new(20, 200);
        snapshot.BeginWrite(schema, 2);
        WriteRow(snapshot, schema, 0, first);
        WriteRow(snapshot, schema, 1, second);
        snapshot.CompleteWrite(2);
        canvas.SetProcessGroupingStyle(ProcessGroupingStyle.Semantic);
        canvas.SetProcessGroupingStyle(ProcessGroupingStyle.None);

        Window window = new() { Width = 1_200, Height = 400, Content = canvas };
        AvaloniaTestHost.ShowActivated(window);
        Dispatcher.UIThread.RunJobs();

        ProcessTableColumn[] columns = GetField<ProcessTableColumn[]>(canvas, "_columns");
        int commandLineIndex = Array.FindIndex(columns, static column => column.Kind == ProcessTableColumnKind.CommandLine);
        Assert.True(commandLineIndex > 0);
        // A point the expansion covers that is not the Command line column itself
        double pressX = commandLineIndex > 1
            ? columns[1].Left + 4
            : columns[^1].Right - 4;
        double rowsTop = (double)typeof(ProcessTableCanvas)
            .GetProperty("RowsTop", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(canvas)!;
        ProcessTableMetrics metrics = GetField<ProcessTableMetrics>(canvas, "_metrics");
        int[] visibleRowIndexes = GetField<int[]>(canvas, "_visibleRowIndexes");
        ProcessStaticData?[] staticRows = GetField<ProcessSnapshotBuffer>(canvas, "_snapshot").StaticRows;
        ProcessInstanceKey firstVisible = staticRows[visibleRowIndexes[0]]!.InstanceKey;

        typeof(ProcessTableCanvas)
            .GetMethod("ExpandCommandLine", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(canvas, [firstVisible]);
        Point press = canvas.TranslatePoint(new Point(pressX, rowsTop + metrics.RowHeight / 2), window)!.Value;
        window.MouseDown(press, MouseButton.Left);
        window.MouseUp(press, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(GetField<ProcessInstanceKey?>(canvas, "_expandedCommandLineProcess"));
        Assert.Empty(GetField<HashSet<ProcessInstanceKey>>(canvas, "_selectedProcesses"));
        window.Close();
    });

    private static void WriteRow(
        ProcessSnapshotBuffer snapshot,
        ProcessDataSchema schema,
        int rowIndex,
        ProcessInstanceKey instanceKey)
    {
        const string path = @"C:\Apps\app.exe";
        ProcessStaticData staticData = new()
        {
            InstanceKey = instanceKey,
            IsCreationTimeKnown = true,
            ParentProcessID = -1,
            Image = new ProcessImageIdentity(
                key: "app.exe",
                "app.exe",
                path,
                description: string.Empty,
                iconSource: default),
            UserName = "user",
            UserSID = "S-1-5-21-1000",
            SessionID = 1,
            NumericValues = new long[schema.StaticNumericCount],
            TextValues = new string?[schema.StaticTextCount]
        };
        ProcessGroupingFacts groupingFacts = new(
            instanceKey,
            IsCreationTimeKnown: true,
            ParentProcessID: -1,
            "app.exe",
            path,
            "S-1-5-21-1000",
            SessionID: 1,
            PackageFullName: string.Empty,
            ApplicationUserModelID: null,
            IsApplicationUserModelIDAmbiguous: false,
            ProcessIndependentWindowState.None,
            IsCritical: false,
            IsProtected: false);
        snapshot.SetRow(
            rowIndex,
            staticData,
            new long[schema.DynamicNumericCount],
            new string?[schema.DynamicTextCount],
            groupingFacts);
    }

    private static T GetField<T>(ProcessTableCanvas canvas, string fieldName) =>
        (T)typeof(ProcessTableCanvas)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(canvas)!;
}
