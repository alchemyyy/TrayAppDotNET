using System.Collections;
using System.Reflection;
using Avalonia;
using Avalonia.Media;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.Services;
using TaskManagerTrayAppDotNET.UI;
using Xunit;

namespace TaskManagerTrayAppDotNET.Tests;

[Collection(TaskManagerTableViewStateTestCollection.CollectionName)]
public sealed class TaskManagerTableControlRenderTests
{
    [Fact]
    public void RenderKeepsOneTextLayoutPerDrawnCellTextAndDropsUndrawnOnes() =>
        AvaloniaTestHost.RunWithFluentTheme(static () =>
        {
            using ProcessIconService processIconService = new();
            TaskManagerTableControl table = new(
                new TaskManagerTableSchema(
                    [
                        new TaskManagerTableColumn(Key: "name", Title: "Name", Width: 100),
                        new TaskManagerTableColumn(Key: "value", Title: "Value", Width: 100)
                    ],
                    minimumColumnWidth: 48),
                processIconService,
                new AppSettings(),
                TestPalettes.Default(),
                new TaskManagerWindowResources(),
                isLightTheme: false);
            table.Measure(new Size(width: 400, height: 400));
            table.Arrange(new Rect(x: 0, y: 0, width: 400, height: 400));

            table.SetRows([Row(key: "a", value: 1), Row(key: "b", value: 1), Row(key: "c", value: 2)]);
            Render(table);
            IDictionary[] layouts = CellTextLayouts(table);
            // Rows showing the same value share one layout
            Assert.Equal([3, 2], layouts.Select(static cache => cache.Count));
            object[] firstNameLayouts = Layouts(layouts[0]);

            table.SetRows([Row(key: "a", value: 1), Row(key: "b", value: 1), Row(key: "c", value: 3)]);
            Render(table);

            Assert.Equal([3, 2], layouts.Select(static cache => cache.Count));
            Assert.Equal(firstNameLayouts, Layouts(layouts[0]));

            table.Dispose();
            Assert.All(layouts, static cache => Assert.Empty(cache));
        });

    private static void Render(TaskManagerTableControl table)
    {
        DrawingGroup drawing = new();
        using DrawingContext context = drawing.Open();
        table.Render(context);
    }

    private static object[] Layouts(IDictionary cache) =>
    [
        .. cache.Values.Cast<object>().Select(static cached =>
            cached.GetType().GetField("Layout")!.GetValue(cached)!)
    ];

    private static IDictionary[] CellTextLayouts(TaskManagerTableControl table)
    {
        FieldInfo field = typeof(TaskManagerTableControl).GetField(
                              "_cellTextLayouts",
                              BindingFlags.Instance | BindingFlags.NonPublic)
                          ?? throw new InvalidOperationException("The cell text layout cache was not found.");
        return [.. ((Array)field.GetValue(table)!).Cast<IDictionary>()];
    }

    private static TaskManagerTableRow Row(string key, long value) =>
        new()
        {
            Key = key,
            Cells =
            [
                TaskManagerTableCell.TextCell(key),
                TaskManagerTableCell.SignedCell(value.ToString(), value)
            ]
        };
}
