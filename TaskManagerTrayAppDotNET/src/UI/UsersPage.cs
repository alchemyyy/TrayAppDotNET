using System.Globalization;
using TaskManagerTrayAppDotNET.Services;
using TrayAppDotNETCommon.UI.ControlMapping;

namespace TaskManagerTrayAppDotNET.UI;

/// <summary>Displays interactive Windows sessions and their process resource usage.</summary>
internal sealed class UsersPage : TaskManagerTablePage, IThreadPoolWorkItem
{
    private static readonly int[] NoWarmProcessIDs = [];

    private readonly ProcessSnapshotService _snapshotService;
    private readonly WindowsUserSessionService _sessionService;
    private readonly ProcessDataSchema _schema;
    private readonly Func<string, bool> _startProcess;
    private readonly Func<ActionConfirmation, Task<bool>> _confirmAction;
    private readonly Action<string, string> _reportMessage;
    private readonly ProcessSnapshotBuffer _snapshot = new();
    private readonly SettingsButton _disconnectButton;
    private readonly SettingsButton _manageUsersButton;
    private readonly SettingsButton _moreButton;
    private readonly SendOrPostCallback _completeRefresh;
    // Render data is built on the thread pool and applied on the UI thread; one refresh runs at a time
    private readonly List<TaskManagerTableRow> _renderRows = [];
    private readonly ColumnHeaderText _CPUHeader = new(nameof(AppStrings.Users_Column_CPU));
    private readonly ColumnHeaderText _memoryHeader = new(nameof(AppStrings.Users_Column_Memory));
    private readonly ColumnHeaderText _diskHeader = new(nameof(AppStrings.Users_Column_Disk));
    private readonly ColumnHeaderText _networkHeader = new(nameof(AppStrings.Users_Column_Network));
    // The previous refresh's rows, so unchanged rows and cell text are reused
    private Dictionary<int, TaskManagerTableRow> _groupRows = [];
    private Dictionary<int, TaskManagerTableRow> _nextGroupRows = [];
    private Dictionary<ProcessInstanceKey, TaskManagerTableRow> _processRows = [];
    private Dictionary<ProcessInstanceKey, TaskManagerTableRow> _nextProcessRows = [];
    private char[] _textBuffer = new char[64];
    private CultureInfo? _rowCulture;
    private SynchronizationContext? _refreshContext;
    private CultureInfo _refreshCulture = CultureInfo.CurrentCulture;
    private Exception? _refreshException;
    private bool _hasRenderData;
    private long _snapshotVersion = -1;
    private bool _disconnectPending;
    private bool _refreshPending;
    private bool _refreshRequested;
    private bool _isPageActive;
    private bool _disposed;

    public UsersPage(
        ProcessSnapshotService snapshotService,
        ProcessIconService processIconService,
        WindowsUserSessionService sessionService,
        AppSettings settings,
        SettingsPalette palette,
        TaskManagerWindowResources resources,
        bool isLightTheme,
        Func<string, bool> startProcess,
        Func<ActionConfirmation, Task<bool>> confirmAction,
        Action<string, string> reportMessage,
        Func<SavedSearch, Task<bool>> confirmDeleteSavedSearch)
        : base(
            title: LocalizationManager.Instance[nameof(AppStrings.Page_Users)],
            ControlMap.Main.UsersPage.ID,
            CreateSchema(resources),
            processIconService,
            settings,
            palette,
            resources,
            isLightTheme,
            startProcess,
            searchPlaceholder: LocalizationManager.Instance[nameof(AppStrings.Users_SearchPlaceholder)],
            settings.UsersSavedSearches,
            settings.UpdateUsersSavedSearches,
            confirmDeleteSavedSearch)
    {
        _snapshotService = snapshotService;
        _sessionService = sessionService;
        _startProcess = startProcess;
        _confirmAction = confirmAction;
        _reportMessage = reportMessage;
        _completeRefresh = CompleteRefresh;
        _schema = ProcessDataSchema.Create(
            [],
            UserSnapshotBuilder.RequiredColumnMask);
        _disconnectButton = AddHeaderAction(label: LocalizationManager.Instance[nameof(AppStrings.Users_Disconnect)], OnDisconnectClick, isEnabled: false)
            .MapTo(ControlMap.Main.UsersPage.Disconnect);
        _manageUsersButton = AddHeaderAction(label: LocalizationManager.Instance[nameof(AppStrings.Users_ManageAccounts)], OnManageUsersClick)
            .MapTo(ControlMap.Main.UsersPage.ManageUserAccounts);
        _moreButton = AddMoreAction(OnMoreClick).MapTo(ControlMap.Main.UsersPage.More);
    }

    private static TaskManagerTableSchema CreateSchema(TaskManagerWindowResources resources) =>
        new(
        [
            new TaskManagerTableColumn(
                Key: "user",
                Title: LocalizationManager.Instance[nameof(AppStrings.Users_Column_User)],
                resources.AxamlTaskManagerTable.UsersNameColumnWidth),
            new TaskManagerTableColumn(
                Key: "status",
                Title: LocalizationManager.Instance[nameof(AppStrings.Services_Column_Status)],
                resources.AxamlTaskManagerTable.UsersStatusColumnWidth),
            new TaskManagerTableColumn(
                Key: "cpu",
                Title: LocalizationManager.Instance[nameof(AppStrings.Users_Column_CPU)],
                resources.AxamlTaskManagerTable.UsersCPUColumnWidth,
                TaskManagerTableAlignment.Right,
                SortDescendingByDefault: true,
                SearchValueKind.Percentage),
            new TaskManagerTableColumn(
                Key: "memory",
                Title: LocalizationManager.Instance[nameof(AppStrings.Users_Column_Memory)],
                resources.AxamlTaskManagerTable.UsersMemoryColumnWidth,
                TaskManagerTableAlignment.Right,
                SortDescendingByDefault: true,
                SearchValueKind.Bytes),
            new TaskManagerTableColumn(
                Key: "disk",
                Title: LocalizationManager.Instance[nameof(AppStrings.Users_Column_Disk)],
                resources.AxamlTaskManagerTable.UsersDiskColumnWidth,
                TaskManagerTableAlignment.Right,
                SortDescendingByDefault: true,
                SearchValueKind.ByteRate),
            new TaskManagerTableColumn(
                Key: "network",
                Title: LocalizationManager.Instance[nameof(AppStrings.Users_Column_Network)],
                resources.AxamlTaskManagerTable.UsersNetworkColumnWidth,
                TaskManagerTableAlignment.Right,
                SortDescendingByDefault: true,
                SearchValueKind.BitRate)
        ], resources.AxamlTaskManagerTable.MinimumColumnWidth);

    protected override void HandleSelectedRowChanged(TaskManagerTableRow? row) =>
        UpdateDisconnectButton(row?.Tag as UserGroupSnapshot);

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
            RequestRefresh();
            return;
        }

        _snapshotService.SnapshotAvailable -= OnSnapshotAvailable;
        _refreshRequested = false;
    }

    private void OnSnapshotAvailable() => RequestRefresh();

    /// <summary>Builds render data on the thread pool, or marks one more build while a build is running.</summary>
    private void RequestRefresh()
    {
        if (_disposed || !_isPageActive) return;
        if (_refreshPending)
        {
            _refreshRequested = true;
            return;
        }

        _refreshPending = true;
        // Completion posts to the requesting context, which keeps its dispatcher priority
        _refreshContext = SynchronizationContext.Current;
        _refreshCulture = CultureInfo.CurrentCulture;
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        try
        {
            _hasRenderData = BuildRenderData();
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
                TADNLog.Log($"Users refresh failed: {buildException}");
            }
            else if (!_disposed && _isPageActive && _hasRenderData)
                ApplyRenderData();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"Users refresh failed: {exception}");
        }
        finally
        {
            _refreshPending = false;
            if (_isPageActive && _refreshRequested)
            {
                _refreshRequested = false;
                RequestRefresh();
            }
        }
    }

    private bool BuildRenderData()
    {
        if (!_snapshotService.TryCopyLatest(
                _snapshot,
                _schema.VisibleMask,
                out int count,
                out long version)
            || version == _snapshotVersion)
            return false;

        _snapshotVersion = version;
        _ = count;
        IReadOnlyList<UserSessionInfo> sessions = _sessionService.ReadSessions();
        if (!UserSnapshotBuilder.TryBuild(_snapshot, sessions, out UserSnapshot userSnapshot))
            return false;

        PopulateRenderData(
            userSnapshot,
            _snapshotService.GetLatestSystemPerformanceSample());
        return true;
    }

    private void PopulateRenderData(
        UserSnapshot snapshot,
        SystemPerformanceSample systemSample)
    {
        CultureInfo culture = _refreshCulture;
        if (!ReferenceEquals(_rowCulture, culture))
        {
            _rowCulture = culture;
            _groupRows.Clear();
            _processRows.Clear();
            _CPUHeader.Reset();
            _memoryHeader.Reset();
            _diskHeader.Reset();
            _networkHeader.Reset();
        }

        int totalRowCount = snapshot.Groups.Count;
        for (int groupIndex = 0; groupIndex < snapshot.Groups.Count; groupIndex++)
            totalRowCount += snapshot.Groups[groupIndex].Processes.Count;
        _renderRows.Clear();
        _renderRows.EnsureCapacity(totalRowCount);

        double totalDiskBytesPerSecond = 0;
        double totalNetworkBytesPerSecond = 0;
        bool hasDiskUsage = false;
        bool hasNetworkUsage = false;
        for (int groupIndex = 0; groupIndex < snapshot.Groups.Count; groupIndex++)
        {
            UserGroupSnapshot group = snapshot.Groups[groupIndex];
            TaskManagerTableRow groupRow = CreateGroupRow(group, culture);
            _renderRows.Add(groupRow);
            for (int processIndex = 0; processIndex < group.Processes.Count; processIndex++)
                _renderRows.Add(GetProcessRow(groupRow.Key, group.Processes[processIndex], culture));

            if (group.HasDiskUsage)
            {
                hasDiskUsage = true;
                totalDiskBytesPerSecond += group.DiskBytesPerSecond;
            }

            if (group.HasNetworkUsage)
            {
                hasNetworkUsage = true;
                totalNetworkBytesPerSecond += group.NetworkBytesPerSecond;
            }
        }

        (_groupRows, _nextGroupRows) = (_nextGroupRows, _groupRows);
        _nextGroupRows.Clear();
        (_processRows, _nextProcessRows) = (_nextProcessRows, _processRows);
        _nextProcessRows.Clear();

        _CPUHeader.Update(
            TaskManagerUsageFormatter.FormatCPUPercent(
                systemSample.CPUAveragePercent,
                culture,
                _CPUHeader.Value),
            culture);
        _memoryHeader.Update(
            TaskManagerUsageFormatter.FormatCPUPercent(
                systemSample.MemoryPercent,
                culture,
                _memoryHeader.Value),
            culture);
        _diskHeader.Update(
            TaskManagerUsageFormatter.FormatDiskRate(
                hasDiskUsage,
                totalDiskBytesPerSecond,
                culture,
                _diskHeader.Value),
            culture);
        _networkHeader.Update(
            TaskManagerUsageFormatter.FormatNetworkRate(
                hasNetworkUsage,
                totalNetworkBytesPerSecond,
                culture,
                _networkHeader.Value),
            culture);
    }

    private void ApplyRenderData()
    {
        SetColumnTitle(columnIndex: 2, _CPUHeader.Text);
        SetColumnTitle(columnIndex: 3, _memoryHeader.Text);
        SetColumnTitle(columnIndex: 4, _diskHeader.Text);
        SetColumnTitle(columnIndex: 5, _networkHeader.Text);
        SetRows(_renderRows);
        UpdateDisconnectButton(SelectedRow?.Tag as UserGroupSnapshot);
    }

    private TaskManagerTableRow CreateGroupRow(UserGroupSnapshot group, CultureInfo culture)
    {
        int sessionID = group.Session.SessionID;
        _groupRows.TryGetValue(sessionID, out TaskManagerTableRow? previous);
        TaskManagerTableRow row = new()
        {
            Key = previous?.Key ?? CreateGroupKey(sessionID),
            IsGroup = true,
            Tag = group,
            Cells =
            [
                TaskManagerTableCell.TextCell(FormatGroupName(group, culture, PreviousText(previous, columnIndex: 0))),
                TaskManagerTableCell.TextCell(
                    TaskManagerUsageFormatter.FormatSessionState(group.Session.State)),
                TaskManagerTableCell.DecimalCell(
                    TaskManagerUsageFormatter.FormatCPUPercent(
                        group.CPUPercent,
                        culture,
                        PreviousText(previous, columnIndex: 2)),
                    group.CPUPercent),
                TaskManagerTableCell.SignedCell(
                    TaskManagerUsageFormatter.FormatMemory(
                        group.WorkingSetBytes,
                        culture,
                        PreviousText(previous, columnIndex: 3)),
                    group.WorkingSetBytes),
                CreateRateCell(
                    group.HasDiskUsage,
                    group.DiskBytesPerSecond,
                    TaskManagerUsageFormatter.FormatDiskRate,
                    culture,
                    PreviousText(previous, columnIndex: 4)),
                CreateRateCell(
                    group.HasNetworkUsage,
                    group.NetworkBytesPerSecond,
                    TaskManagerUsageFormatter.FormatNetworkRate,
                    culture,
                    PreviousText(previous, columnIndex: 5))
            ]
        };
        _nextGroupRows[sessionID] = row;
        return row;
    }

    /// <summary>Formats "user (process count)" into the reused buffer.</summary>
    private string FormatGroupName(UserGroupSnapshot group, CultureInfo culture, string? previous)
    {
        int written;
        while (!MemoryExtensions.TryWrite(
                   _textBuffer,
                   culture,
                   $"{group.Session.UserName} ({group.ProcessCount})",
                   out written))
            _textBuffer = new char[_textBuffer.Length * 2];

        return TaskManagerUsageFormatter.ReuseOrCreate(_textBuffer.AsSpan(start: 0, written), previous);
    }

    /// <summary>Returns the previous row when its process sample is unchanged, otherwise a refreshed row.</summary>
    private TaskManagerTableRow GetProcessRow(
        string groupKey,
        UserProcessSnapshot process,
        CultureInfo culture)
    {
        _processRows.TryGetValue(process.Key, out TaskManagerTableRow? previous);
        TaskManagerTableRow row = previous is { Tag: UserProcessSnapshot previousProcess }
                                  && ReferenceEquals(previous.ParentKey, groupKey)
                                  && previousProcess.Equals(process)
            ? previous
            : CreateProcessRow(groupKey, process, previous, culture);
        _nextProcessRows[process.Key] = row;
        return row;
    }

    private static TaskManagerTableRow CreateProcessRow(
        string groupKey,
        UserProcessSnapshot process,
        TaskManagerTableRow? previous,
        CultureInfo culture) =>
        new()
        {
            Key = previous?.Key ?? $"process:{process.Key.ProcessID}:{process.Key.CreationTimeTicks}",
            ParentKey = groupKey,
            IconSource = process.IconSource,
            Tag = process,
            Cells =
            [
                TaskManagerTableCell.TextCell(process.Name),
                TaskManagerTableCell.Empty,
                TaskManagerTableCell.DecimalCell(
                    TaskManagerUsageFormatter.FormatCPUPercent(
                        process.CPUPercent,
                        culture,
                        PreviousText(previous, columnIndex: 2)),
                    process.CPUPercent),
                TaskManagerTableCell.SignedCell(
                    TaskManagerUsageFormatter.FormatMemory(
                        process.WorkingSetBytes,
                        culture,
                        PreviousText(previous, columnIndex: 3)),
                    process.WorkingSetBytes),
                CreateRateCell(
                    process.HasDiskUsage,
                    process.DiskBytesPerSecond,
                    TaskManagerUsageFormatter.FormatDiskRate,
                    culture,
                    PreviousText(previous, columnIndex: 4)),
                CreateRateCell(
                    process.HasNetworkUsage,
                    process.NetworkBytesPerSecond,
                    TaskManagerUsageFormatter.FormatNetworkRate,
                    culture,
                    PreviousText(previous, columnIndex: 5))
            ]
        };

    private static TaskManagerTableCell CreateRateCell(
        bool isAvailable,
        double bytesPerSecond,
        Func<bool, double, CultureInfo?, string?, string> formatter,
        CultureInfo culture,
        string? previous) =>
        isAvailable
            ? TaskManagerTableCell.DecimalCell(
                formatter(arg1: true, bytesPerSecond, culture, previous),
                bytesPerSecond)
            : TaskManagerTableCell.Empty;

    private static string? PreviousText(TaskManagerTableRow? previous, int columnIndex) =>
        previous?.Cells[columnIndex].Text;

    private static string CreateGroupKey(int sessionID) => $"user:{sessionID}";

    private void UpdateDisconnectButton(UserGroupSnapshot? group) =>
        _disconnectButton.IsEnabled = !_disconnectPending && group?.CanDisconnect == true;

    private const int AccessDeniedErrorCode = 5;

    /// <summary>Retries the disconnect through the elevated broker; returns true when the original error is superseded.</summary>
    private async Task<bool> TryDisconnectElevatedAsync(int sessionID)
    {
        ElevatedActionCoordinator? coordinator = AppServices.ElevatedActions;
        if (coordinator == null) return false;

        ElevatedActionResult result = await coordinator.DisconnectSessionAsync(sessionID);
        if (result.Declined || _disposed) return true;
        if (!result.Serviced) return false;
        if (result.Success)
        {
            _snapshotService.RequestRefresh();
            return true;
        }

        _reportMessage(arg1: LocalizationManager.Instance[nameof(AppStrings.Users_DisconnectFailed_Title)], result.Message);
        return true;
    }

    private void OnDisconnectClick(object? sender, EventArgs eventArgs)
    {
        if (SelectedRow?.Tag is UserGroupSnapshot group)
            _ = DisconnectAsync(group);
    }

    private async Task DisconnectAsync(UserGroupSnapshot group)
    {
        if (_disposed || _disconnectPending || !group.CanDisconnect) return;

        _disconnectPending = true;
        UpdateDisconnectButton(group);
        try
        {
            _ = await ActionConfirmations.RunIfConfirmedAsync(
                ActionConfirmations.Disconnect(group.Session, CurrentSessionID),
                _confirmAction,
                () => DisconnectConfirmedAsync(group));
        }
        catch (Exception exception)
        {
            TADNLog.Log($"Disconnect user session failed: {exception}");
            if (!_disposed) _reportMessage(arg1: LocalizationManager.Instance[nameof(AppStrings.Users_DisconnectFailed_Title)], exception.Message);
        }
        finally
        {
            _disconnectPending = false;
            if (!_disposed) UpdateDisconnectButton(SelectedRow?.Tag as UserGroupSnapshot);
        }
    }

    private static int CurrentSessionID
    {
        get
        {
            using System.Diagnostics.Process current = System.Diagnostics.Process.GetCurrentProcess();
            return current.SessionId;
        }
    }

    private async Task DisconnectConfirmedAsync(UserGroupSnapshot group)
    {
        if (_disposed) return;

        UserSessionActionResult result = await Task.Run(() => _sessionService.Disconnect(group.Session));
        if (_disposed) return;
        if (!result.Succeeded)
        {
            if (result.NativeErrorCode == AccessDeniedErrorCode
                && await TryDisconnectElevatedAsync(group.Session.SessionID))
                return;

            _reportMessage(
                arg1: LocalizationManager.Instance[nameof(AppStrings.Users_DisconnectFailed_Title)],
                string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? LocalizationManager.Instance[nameof(AppStrings.Users_DisconnectFailed_Message)]
                    : result.ErrorMessage);
            return;
        }

        _snapshotService.RequestRefresh();
    }

    private void OnManageUsersClick(object? sender, EventArgs eventArgs) =>
        _ = _startProcess("ms-settings:otherusers");

    private void OnMoreClick(object? sender, EventArgs eventArgs)
    {
        ContextMenuEntryBuilder entries = new();
        entries.Add(new ContextMenuEntry(Text: LocalizationManager.Instance[nameof(AppStrings.Common_Refresh)], _snapshotService.RequestRefresh)
        {
            Node = ControlMap.UsersMoreMenu.Refresh
        });
        UserGroupSnapshot? group = SelectedRow?.Tag as UserGroupSnapshot;
        if (!_disconnectPending && group?.CanDisconnect == true)
        {
            entries.Add(new ContextMenuEntry(Text: LocalizationManager.Instance[nameof(AppStrings.Users_Disconnect)], () =>
            {
                if (SelectedRow?.Tag is UserGroupSnapshot selectedGroup)
                    _ = DisconnectAsync(selectedGroup);
            }) { Node = ControlMap.UsersMoreMenu.Disconnect });
        }

        entries.Add(new ContextMenuEntry(
            Text: LocalizationManager.Instance[nameof(AppStrings.Users_ManageAccounts)],
            () => _ = _startProcess("ms-settings:otherusers"))
        {
            Node = ControlMap.UsersMoreMenu.ManageUserAccounts
        });
        ShowActionMenu(_moreButton, ControlMap.UsersMoreMenu.ID, entries.ToList());
    }

    public override void Dispose()
    {
        if (_disposed) return;

        SetPageActive(false);
        _disposed = true;
        base.Dispose();
    }

    /// <summary>Holds one live aggregate column header, formatted again only when its value text changes.</summary>
    private sealed class ColumnHeaderText(string labelKey)
    {
        public string? Value { get; private set; }
        public string Text { get; private set; } = string.Empty;

        public void Update(string value, CultureInfo culture)
        {
            if (ReferenceEquals(value, Value)) return;

            Value = value;
            Text = string.Format(
                culture,
                LocalizationManager.Instance[nameof(AppStrings.Users_HeaderFormat)],
                value,
                LocalizationManager.Instance[labelKey]);
        }

        public void Reset()
        {
            Value = null;
            Text = string.Empty;
        }
    }
}
