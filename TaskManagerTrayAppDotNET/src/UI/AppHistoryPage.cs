using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using TaskManagerTrayAppDotNET.Services;
using TrayAppDotNETCommon.UI.ControlMapping;

namespace TaskManagerTrayAppDotNET.UI;

/// <summary>Displays session-scoped per-application CPU and network history.</summary>
internal sealed class AppHistoryPage : TaskManagerTablePage, IThreadPoolWorkItem
{
    private const int CPUTimeColumnIndex = 1;
    private const int NetworkColumnIndex = 2;
    private const int NotificationsColumnIndex = 3;
    private const int MaximumNotificationTextLength = 64;
    private static readonly int[] NoWarmProcessIDs = [];

    private readonly ProcessSnapshotService _snapshotService;
    private readonly AppHistoryStore _historyStore;
    private readonly ProcessDataSchema _schema;
    private readonly ProcessSnapshotBuffer _snapshot = new();
    private readonly TextBlock _historyDescription;
    private readonly SettingsButton _deleteHistoryButton;
    private readonly SettingsButton _moreButton;
    private readonly SendOrPostCallback _completeRefresh;
    // Render data is built on the thread pool and applied on the UI thread; one refresh runs at a time
    private readonly List<TaskManagerTableRow> _renderRows = [];
    // The previous refresh's rows by entry key, so unchanged rows and cell text are reused
    private Dictionary<string, TaskManagerTableRow> _rows = new(StringComparer.Ordinal);
    private Dictionary<string, TaskManagerTableRow> _nextRows = new(StringComparer.Ordinal);
    private CultureInfo? _rowCulture;
    private SynchronizationContext? _refreshContext;
    private CultureInfo _refreshCulture = CultureInfo.CurrentCulture;
    private Exception? _refreshException;
    private bool _refreshConsumesSnapshot;
    private long _refreshRenderedVersion;
    private long _renderVersion;
    private bool _hasRenderData;
    private long _snapshotVersion = -1;
    private long _historyVersion = -1;
    private bool _refreshPending;
    private bool _refreshRequested;
    private bool _isPageActive;
    private bool _disposed;

    public AppHistoryPage(
        ProcessSnapshotService snapshotService,
        ProcessIconService processIconService,
        AppHistoryStore historyStore,
        AppSettings settings,
        SettingsPalette palette,
        TaskManagerWindowResources resources,
        bool isLightTheme,
        Func<string, bool> startProcess,
        Func<SavedSearch, Task<bool>> confirmDeleteSavedSearch)
        : base(
            title: L(nameof(AppStrings.AppHistory_Title)),
            ControlMap.Main.AppHistoryPage.ID,
            CreateSchema(resources),
            processIconService,
            settings,
            palette,
            resources,
            isLightTheme,
            startProcess,
            searchPlaceholder: L(nameof(AppStrings.AppHistory_SearchPlaceholder)),
            settings.AppHistorySavedSearches,
            settings.UpdateAppHistorySavedSearches,
            confirmDeleteSavedSearch)
    {
        _snapshotService = snapshotService;
        _historyStore = historyStore;
        _schema = ProcessDataSchema.Create(
            [],
            AppHistoryStore.RequiredColumnMask);
        _completeRefresh = CompleteRefresh;

        _deleteHistoryButton = new SettingsButton(
            text: L(nameof(AppStrings.AppHistory_DeleteUsageHistory)),
            palette,
            transparentBase: true)
        {
            HorizontalAlignment = HorizontalAlignment.Left, Padding = resources.AxamlTaskManagerTable.LinkButtonPadding
        };
        _deleteHistoryButton.MapTo(ControlMap.Main.AppHistoryPage.DeleteUsageHistory);
        _deleteHistoryButton.Click += OnDeleteHistoryClick;
        _historyDescription = TrayAppDotNETSettingsUI.DescriptionText(string.Empty, palette);
        StackPanel information = new()
        {
            Spacing = resources.AxamlTaskManagerTable.InformationSpacing,
            Children = { _historyDescription, _deleteHistoryButton }
        };
        SetInformationContent(information);
        UpdateHistoryDescription();

        _moreButton = AddMoreAction(OnMoreClick).MapTo(ControlMap.Main.AppHistoryPage.More);
    }

    private static TaskManagerTableSchema CreateSchema(TaskManagerWindowResources resources) =>
        new(
        [
            new TaskManagerTableColumn(
                Key: "name",
                Title: L(nameof(AppStrings.AppHistory_Column_Name)),
                resources.AxamlTaskManagerTable.AppHistoryNameColumnWidth),
            new TaskManagerTableColumn(
                Key: "cpuTime",
                Title: L(nameof(AppStrings.AppHistory_Column_CPUTime)),
                resources.AxamlTaskManagerTable.AppHistoryCPUTimeColumnWidth,
                TaskManagerTableAlignment.Right,
                SortDescendingByDefault: true,
                SearchValueKind.Duration),
            new TaskManagerTableColumn(
                Key: "network",
                Title: L(nameof(AppStrings.AppHistory_Column_Network)),
                resources.AxamlTaskManagerTable.AppHistoryNetworkColumnWidth,
                TaskManagerTableAlignment.Right,
                SortDescendingByDefault: true,
                SearchValueKind.Bytes),
            new TaskManagerTableColumn(
                Key: "notifications",
                Title: L(nameof(AppStrings.AppHistory_Column_Notifications)),
                resources.AxamlTaskManagerTable.AppHistoryNotificationsColumnWidth,
                TaskManagerTableAlignment.Right,
                SortDescendingByDefault: true,
                SearchValueKind.Number)
        ], resources.AxamlTaskManagerTable.MinimumColumnWidth);

    internal override void SetPageActive(bool isActive)
    {
        if (_disposed || _isPageActive == isActive) return;

        _isPageActive = isActive;
        if (isActive)
        {
            _snapshotService.SnapshotAvailable += OnSnapshotAvailable;
            _snapshotService.SetActiveSchema(_schema);
            _snapshotService.SetWarmProcesses(
                _schema.VisibleMask,
                NoWarmProcessIDs,
                count: 0,
                sampleEveryProcess: true);
            _snapshotService.RequestRefresh();
            RequestRefresh(false);
            return;
        }

        _snapshotService.SnapshotAvailable -= OnSnapshotAvailable;
        _refreshRequested = false;
        _historyStore.PauseSampling();
    }

    private void OnSnapshotAvailable() =>
        RequestRefresh(true);

    /// <summary>Builds render data on the thread pool, or marks one more build while a build is running.</summary>
    private void RequestRefresh(bool consumeLatestSnapshot)
    {
        if (_disposed || !_isPageActive) return;
        if (_refreshPending)
        {
            _refreshRequested = true;
            return;
        }

        _refreshPending = true;
        _refreshConsumesSnapshot = consumeLatestSnapshot;
        _refreshRenderedVersion = _historyVersion;
        // Completion posts to the requesting context, which keeps its dispatcher priority
        _refreshContext = SynchronizationContext.Current;
        _refreshCulture = CultureInfo.CurrentCulture;
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        try
        {
            _hasRenderData = BuildRenderData(_refreshConsumesSnapshot, _refreshRenderedVersion);
        }
        catch (Exception exception)
        {
            _hasRenderData = false;
            _refreshException = exception;
        }

        SynchronizationContext? context = _refreshContext;
        if (context == null)
            CompleteRefresh(state: null);
        else
            context.Post(_completeRefresh, state: null);
    }

    private void CompleteRefresh(object? state)
    {
        try
        {
            Exception? buildException = _refreshException;
            if (buildException != null)
            {
                _refreshException = null;
                TADNLog.Log($"App history refresh failed: {buildException}");
            }
            else if (!_disposed && _isPageActive && _hasRenderData)
            {
                _historyVersion = _renderVersion;
                SetRows(_renderRows);
            }
        }
        catch (Exception exception)
        {
            TADNLog.Log($"App history refresh failed: {exception}");
        }
        finally
        {
            _refreshPending = false;
            if (_isPageActive && _refreshRequested)
            {
                _refreshRequested = false;
                RequestRefresh(true);
            }
        }
    }

    private bool BuildRenderData(
        bool consumeLatestSnapshot,
        long renderedVersion)
    {
        if (consumeLatestSnapshot
            && _snapshotService.TryCopyLatest(
                _snapshot,
                _schema.VisibleMask,
                out int count,
                out long snapshotVersion)
            && snapshotVersion != _snapshotVersion)
        {
            _ = count;
            _snapshotVersion = snapshotVersion;
            _ = _historyStore.Consume(_snapshot);
        }

        AppHistorySnapshot snapshot = _historyStore.GetSnapshot();
        if (snapshot.Version == renderedVersion) return false;

        CultureInfo culture = _refreshCulture;
        if (!ReferenceEquals(_rowCulture, culture))
        {
            _rowCulture = culture;
            _rows.Clear();
        }

        _renderRows.Clear();
        _renderRows.EnsureCapacity(snapshot.Entries.Count);
        for (int entryIndex = 0; entryIndex < snapshot.Entries.Count; entryIndex++)
        {
            AppHistoryEntry entry = snapshot.Entries[entryIndex];
            _rows.TryGetValue(entry.Key, out TaskManagerTableRow? previous);
            TaskManagerTableRow row = previous is { Tag: AppHistoryEntry previousEntry } && previousEntry.Equals(entry)
                ? previous
                : CreateRow(entry, previous, culture);
            _nextRows[entry.Key] = row;
            _renderRows.Add(row);
        }

        (_rows, _nextRows) = (_nextRows, _rows);
        _nextRows.Clear();
        _renderVersion = snapshot.Version;
        return true;
    }

    private static TaskManagerTableRow CreateRow(
        AppHistoryEntry entry,
        TaskManagerTableRow? previous,
        CultureInfo culture)
    {
        TaskManagerTableCell notifications = entry.NotificationsAvailable
            ? TaskManagerTableCell.SignedCell(
                FormatNotificationCount(
                    entry.NotificationCount,
                    culture,
                    previous?.Cells[NotificationsColumnIndex].Text),
                entry.NotificationCount)
            : TaskManagerTableCell.Empty;
        TaskManagerTableCell previousCPUTime = previous?.Cells[CPUTimeColumnIndex] ?? TaskManagerTableCell.Empty;
        // CPU time text depends only on the tick count
        string CPUTimeText = previousCPUTime.SortValue.Kind == TaskManagerTableSortValueKind.Signed
                             && previousCPUTime.SortValue.Signed == entry.CPUTimeTicks
            ? previousCPUTime.Text
            : TaskManagerUsageFormatter.FormatCPUTime(entry.CPUTimeTicks);
        return new TaskManagerTableRow
        {
            Key = entry.Key,
            IconSource = entry.IconSource,
            Tag = entry,
            Cells =
            [
                TaskManagerTableCell.TextCell(entry.Name),
                TaskManagerTableCell.SignedCell(
                    CPUTimeText,
                    entry.CPUTimeTicks),
                TaskManagerTableCell.DecimalCell(
                    TaskManagerUsageFormatter.FormatAppHistoryNetwork(
                        entry.NetworkBytes,
                        culture,
                        previous?.Cells[NetworkColumnIndex].Text),
                    entry.NetworkBytes),
                notifications
            ]
        };
    }

    private static string FormatNotificationCount(long count, CultureInfo culture, string? previous)
    {
        Span<char> buffer = stackalloc char[MaximumNotificationTextLength];
        return count.TryFormat(buffer, out int written, format: "N0", culture)
            ? TaskManagerUsageFormatter.ReuseOrCreate(buffer[..written], previous)
            : count.ToString(format: "N0", culture);
    }

    private void OnDeleteHistoryClick(object? sender, EventArgs eventArgs)
    {
        _historyStore.DeleteHistory();
        UpdateHistoryDescription();
        RequestRefresh(false);
    }

    private void UpdateHistoryDescription()
    {
        _historyDescription.Text = string.Format(
            CultureInfo.CurrentCulture,
            L(nameof(AppStrings.AppHistory_DescriptionFormat)),
            _historyStore.StartedAt.ToString("g", CultureInfo.CurrentCulture));
    }

    private void OnMoreClick(object? sender, EventArgs eventArgs)
    {
        ContextMenuEntryBuilder entries = new();
        entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.Common_Refresh)), _snapshotService.RequestRefresh)
        {
            Node = ControlMap.AppHistoryMoreMenu.Refresh
        });
        entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.AppHistory_DeleteUsageHistory)), () =>
        {
            _historyStore.DeleteHistory();
            UpdateHistoryDescription();
            RequestRefresh(false);
        }) { Node = ControlMap.AppHistoryMoreMenu.DeleteUsageHistory });
        ShowActionMenu(_moreButton, ControlMap.AppHistoryMoreMenu.ID, entries.ToList());
    }

    public override void Dispose()
    {
        if (_disposed) return;

        SetPageActive(false);
        _disposed = true;
        _deleteHistoryButton.Click -= OnDeleteHistoryClick;
        base.Dispose();
    }

    private static string L(string key) => LocalizationManager.Instance[key];
}
