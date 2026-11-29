using Avalonia.Threading;
using TaskManagerTrayAppDotNET.Services;
using TrayAppDotNETCommon.UI.ControlMapping;

namespace TaskManagerTrayAppDotNET.UI;

/// <summary>Enumerates and controls local Windows services without blocking the UI thread.</summary>
internal sealed class ServicesPage : TaskManagerTablePage, IThreadPoolWorkItem
{
    private const int PIDColumnIndex = 1;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(3);

    private readonly WindowsServiceManager _serviceManager;
    private readonly Func<string, bool> _startProcess;
    private readonly Func<WindowsServiceSnapshot, Task<bool>> _confirmDisable;
    private readonly Action<string, string> _reportMessage;
    private readonly DispatcherTimer _refreshTimer;
    private readonly SettingsButton _startButton;
    private readonly SettingsButton _stopButton;
    private readonly SettingsButton _restartButton;
    private readonly SettingsButton _disableButton;
    private readonly SettingsButton _openServicesButton;
    private readonly SettingsButton _moreButton;
    private readonly SendOrPostCallback _completeQuery;
    private readonly List<TaskManagerTableRow> _rows = [];
    // The previous refresh's rows by service name, so unchanged rows are reused
    private Dictionary<string, TaskManagerTableRow> _rowsByName = new(StringComparer.Ordinal);
    private Dictionary<string, TaskManagerTableRow> _nextRowsByName = new(StringComparer.Ordinal);
    // The query runs on the thread pool; one query runs at a time
    private SynchronizationContext? _queryContext;
    private WindowsServiceQueryResult? _queryResult;
    private Exception? _queryException;
    private bool _queryReportFailure;
    private bool _queryRefreshConfiguration;
    private bool _queryPending;
    private bool _operationPending;
    private bool _isPageActive;
    private bool _disposed;

    public ServicesPage(
        WindowsServiceManager serviceManager,
        ProcessIconService processIconService,
        AppSettings settings,
        SettingsPalette palette,
        TaskManagerWindowResources resources,
        bool isLightTheme,
        Func<string, bool> startProcess,
        Func<WindowsServiceSnapshot, Task<bool>> confirmDisable,
        Action<string, string> reportMessage,
        Func<SavedSearch, Task<bool>> confirmDeleteSavedSearch)
        : base(
            title: LocalizationManager.Instance[nameof(AppStrings.Page_Services)],
            ControlMap.Main.ServicesPage.ID,
            CreateSchema(resources),
            processIconService,
            settings,
            palette,
            resources,
            isLightTheme,
            startProcess,
            searchPlaceholder: LocalizationManager.Instance[nameof(AppStrings.Services_SearchPlaceholder)],
            settings.ServicesSavedSearches,
            settings.UpdateServicesSavedSearches,
            confirmDeleteSavedSearch)
    {
        _serviceManager = serviceManager;
        _startProcess = startProcess;
        _confirmDisable = confirmDisable;
        _reportMessage = reportMessage;
        _completeQuery = CompleteQuery;
        _startButton = AddHeaderAction(label: LocalizationManager.Instance[nameof(AppStrings.Services_Start)], OnStartClick, isEnabled: false)
            .MapTo(ControlMap.Main.ServicesPage.Start);
        _stopButton = AddHeaderAction(label: LocalizationManager.Instance[nameof(AppStrings.Services_Stop)], OnStopClick, isEnabled: false)
            .MapTo(ControlMap.Main.ServicesPage.Stop);
        _restartButton = AddHeaderAction(label: LocalizationManager.Instance[nameof(AppStrings.Services_Restart)], OnRestartClick, isEnabled: false)
            .MapTo(ControlMap.Main.ServicesPage.Restart);
        _disableButton = AddHeaderAction(label: LocalizationManager.Instance[nameof(AppStrings.Window_DisableService_Button)], OnDisableClick, isEnabled: false)
            .MapTo(ControlMap.Main.ServicesPage.Disable);
        _openServicesButton = AddHeaderAction(label: LocalizationManager.Instance[nameof(AppStrings.Services_OpenServices)], OnOpenServicesClick)
            .MapTo(ControlMap.Main.ServicesPage.OpenServices);
        _moreButton = AddMoreAction(OnMoreClick).MapTo(ControlMap.Main.ServicesPage.More);

        _refreshTimer = new DispatcherTimer { Interval = RefreshInterval };
        _refreshTimer.Tick += OnRefreshTimerTick;
    }

    private static TaskManagerTableSchema CreateSchema(TaskManagerWindowResources resources) =>
        new(
        [
            new TaskManagerTableColumn(
                Key: "name",
                Title: LocalizationManager.Instance[nameof(AppStrings.Services_Column_Name)],
                resources.AxamlTaskManagerTable.ServicesNameColumnWidth),
            new TaskManagerTableColumn(
                Key: "pid",
                Title: LocalizationManager.Instance[nameof(AppStrings.Services_Column_PID)],
                resources.AxamlTaskManagerTable.ServicesPIDColumnWidth,
                TaskManagerTableAlignment.Right,
                SortDescendingByDefault: true,
                SearchValueKind.Number),
            new TaskManagerTableColumn(
                Key: "description",
                Title: LocalizationManager.Instance[nameof(AppStrings.Services_Column_Description)],
                resources.AxamlTaskManagerTable.ServicesDescriptionColumnWidth),
            new TaskManagerTableColumn(
                Key: "status",
                Title: LocalizationManager.Instance[nameof(AppStrings.Services_Column_Status)],
                resources.AxamlTaskManagerTable.ServicesStatusColumnWidth),
            new TaskManagerTableColumn(
                Key: "group",
                Title: LocalizationManager.Instance[nameof(AppStrings.Services_Column_Group)],
                resources.AxamlTaskManagerTable.ServicesGroupColumnWidth)
        ], resources.AxamlTaskManagerTable.MinimumColumnWidth);

    protected override void HandleSelectedRowChanged(TaskManagerTableRow? row) =>
        UpdateActionButtons(row?.Tag as WindowsServiceSnapshot);

    protected override void HandleRowActivated(TaskManagerTableRow row)
    {
        if (row.Tag is not WindowsServiceSnapshot service) return;
        WindowsServiceActionState state = WindowsServiceState.GetActionState(service);
        if (state.CanStart) _ = RunActionAsync(WindowsServiceAction.Start, service);
    }

    private void OnRefreshTimerTick(object? sender, EventArgs eventArgs) =>
        RequestRefresh(reportFailure: false, refreshConfiguration: false);

    internal override void SetPageActive(bool isActive)
    {
        if (_disposed || _isPageActive == isActive) return;

        _isPageActive = isActive;
        if (isActive)
        {
            _refreshTimer.Start();
            RequestRefresh(reportFailure: true, refreshConfiguration: false);
            return;
        }

        _refreshTimer.Stop();
    }

    /// <summary>Queries services on the thread pool unless a query is already running.</summary>
    private void RequestRefresh(bool reportFailure, bool refreshConfiguration)
    {
        if (_disposed || !_isPageActive || _queryPending) return;

        _queryPending = true;
        _queryReportFailure = reportFailure;
        _queryRefreshConfiguration = refreshConfiguration;
        // Completion posts to the requesting context, which keeps its dispatcher priority
        _queryContext = SynchronizationContext.Current;
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        try
        {
            _queryResult = _serviceManager.QueryServices(_queryRefreshConfiguration);
        }
        catch (Exception exception)
        {
            _queryException = exception;
        }

        SynchronizationContext? context = _queryContext;
        if (context != null)
        {
            context.Post(_completeQuery, state: null);
            return;
        }

        // Without a context the completion runs here, as an await's would; reporting from this thread can throw, and an
        // exception leaving a thread-pool work item would end the process
        try
        {
            CompleteQuery(state: null);
        }
        catch (Exception exception)
        {
            TADNLog.Log($"Service refresh failed: {exception}");
        }
    }

    private void CompleteQuery(object? state)
    {
        bool reportFailure = _queryReportFailure;
        WindowsServiceQueryResult? result = _queryResult;
        Exception? queryException = _queryException;
        _queryResult = null;
        _queryException = null;
        try
        {
            if (queryException != null)
            {
                ReportRefreshException(queryException, reportFailure);
                return;
            }

            if (_disposed || !_isPageActive || result == null) return;
            if (!result.Succeeded)
            {
                if (reportFailure)
                {
                    _reportMessage(
                        arg1: LocalizationManager.Instance[nameof(AppStrings.Services_Unavailable_Title)],
                        string.IsNullOrWhiteSpace(result.ErrorMessage)
                            ? LocalizationManager.Instance[nameof(AppStrings.Services_Unavailable_Message)]
                            : result.ErrorMessage);
                }

                return;
            }

            _rows.Clear();
            _rows.EnsureCapacity(result.Services.Count);
            for (int serviceIndex = 0; serviceIndex < result.Services.Count; serviceIndex++)
            {
                WindowsServiceSnapshot service = result.Services[serviceIndex];
                _rowsByName.TryGetValue(service.ServiceName, out TaskManagerTableRow? previous);
                TaskManagerTableRow row = previous is { Tag: WindowsServiceSnapshot previousService }
                                          && previousService.Equals(service)
                    ? previous
                    : CreateRow(service, previous);
                _nextRowsByName[service.ServiceName] = row;
                _rows.Add(row);
            }

            (_rowsByName, _nextRowsByName) = (_nextRowsByName, _rowsByName);
            _nextRowsByName.Clear();
            SetRows(_rows);
            UpdateActionButtons(SelectedRow?.Tag as WindowsServiceSnapshot);
        }
        catch (Exception exception)
        {
            ReportRefreshException(exception, reportFailure);
        }
        finally
        {
            _queryPending = false;
        }
    }

    private void ReportRefreshException(Exception exception, bool reportFailure)
    {
        TADNLog.Log($"Service refresh failed: {exception}");
        if (reportFailure && !_disposed)
            _reportMessage(arg1: LocalizationManager.Instance[nameof(AppStrings.Services_Unavailable_Title)], exception.Message);
    }

    private static TaskManagerTableRow CreateRow(WindowsServiceSnapshot service, TaskManagerTableRow? previous)
    {
        TaskManagerTableCell previousPID = previous?.Cells[PIDColumnIndex] ?? TaskManagerTableCell.Empty;
        string pidText = previousPID.SortValue.Kind == TaskManagerTableSortValueKind.Unsigned
                         && previousPID.SortValue.Unsigned == service.PID
            ? previousPID.Text
            : service.PID == 0
                ? string.Empty
                : service.PID.ToString();
        return new TaskManagerTableRow
        {
            Key = service.ServiceName,
            Tag = service,
            Cells =
            [
                TaskManagerTableCell.TextCell(service.ServiceName),
                TaskManagerTableCell.UnsignedCell(pidText, service.PID),
                TaskManagerTableCell.TextCell(service.Description),
                TaskManagerTableCell.TextCell(WindowsServiceState.GetStatusText(service.Status)),
                TaskManagerTableCell.TextCell(service.Group)
            ]
        };
    }

    private void UpdateActionButtons(WindowsServiceSnapshot? service)
    {
        WindowsServiceActionState state = service == null
            ? default
            : WindowsServiceState.GetActionState(service);
        _startButton.IsEnabled = !_operationPending && state.CanStart;
        _stopButton.IsEnabled = !_operationPending && state.CanStop;
        _restartButton.IsEnabled = !_operationPending && state.CanRestart;
        _disableButton.IsEnabled = !_operationPending && state.CanDisable;
    }

    private void OnStartClick(object? sender, EventArgs eventArgs) =>
        RunSelectedAction(WindowsServiceAction.Start);

    private void OnStopClick(object? sender, EventArgs eventArgs) =>
        RunSelectedAction(WindowsServiceAction.Stop);

    private void OnRestartClick(object? sender, EventArgs eventArgs) =>
        RunSelectedAction(WindowsServiceAction.Restart);

    private void OnDisableClick(object? sender, EventArgs eventArgs) =>
        RunSelectedAction(WindowsServiceAction.Disable);

    private const int AccessDeniedErrorCode = 5;

    private void RunSelectedAction(WindowsServiceAction action)
    {
        if (SelectedRow?.Tag is WindowsServiceSnapshot service)
            _ = RunActionAsync(action, service);
    }

    /// <summary>Retries a denied service action through the elevated broker; returns true when the original error is superseded.</summary>
    private async Task<bool> TryRunActionElevatedAsync(WindowsServiceAction action, WindowsServiceSnapshot service)
    {
        ElevatedActionCoordinator? coordinator = AppServices.ElevatedActions;
        if (coordinator == null) return false;

        BrokerServiceVerb verb = action switch
        {
            WindowsServiceAction.Start => BrokerServiceVerb.Start,
            WindowsServiceAction.Stop => BrokerServiceVerb.Stop,
            WindowsServiceAction.Restart => BrokerServiceVerb.Restart,
            _ => BrokerServiceVerb.Disable
        };
        ElevatedActionResult result = await coordinator.ServiceControlAsync(service.ServiceName, verb);
        if (result.Declined || _disposed) return true;
        if (!result.Serviced) return false;
        if (!result.Success)
        {
            _reportMessage(GetFailureTitle(action), result.Message);
        }

        return true;
    }

    private async Task RunActionAsync(
        WindowsServiceAction action,
        WindowsServiceSnapshot service)
    {
        if (_disposed || _operationPending || !CanRunAction(service, action)) return;
        if (action == WindowsServiceAction.Disable && !await _confirmDisable(service)) return;
        if (_disposed) return;

        _operationPending = true;
        UpdateActionButtons(service);
        try
        {
            WindowsServiceOperationResult result = await Task.Run(() => action switch
            {
                WindowsServiceAction.Start => WindowsServiceManager.Start(service.ServiceName),
                WindowsServiceAction.Stop => WindowsServiceManager.Stop(service.ServiceName),
                WindowsServiceAction.Restart => WindowsServiceManager.Restart(service.ServiceName),
                WindowsServiceAction.Disable => _serviceManager.Disable(service.ServiceName),
                _ => throw new ArgumentOutOfRangeException(nameof(action), action, message: "Unknown service action.")
            });
            if (_disposed) return;
            if (!result.Succeeded)
            {
                if (result.Win32ErrorCode == AccessDeniedErrorCode
                    && await TryRunActionElevatedAsync(action, service))
                    return;

                _reportMessage(
                    GetFailureTitle(action),
                    string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? string.Format(
                            System.Globalization.CultureInfo.CurrentCulture,
                            LocalizationManager.Instance[nameof(AppStrings.Services_ActionFailed_MessageFormat)],
                            GetActionLabel(action),
                            service.ServiceName)
                        : result.ErrorMessage);
            }
        }
        catch (Exception exception)
        {
            TADNLog.Log($"Service {action} failed for '{service.ServiceName}': {exception}");
            if (!_disposed) _reportMessage(GetFailureTitle(action), exception.Message);
        }
        finally
        {
            _operationPending = false;
            if (!_disposed)
            {
                UpdateActionButtons(SelectedRow?.Tag as WindowsServiceSnapshot);
                RequestRefresh(
                    reportFailure: false,
                    action == WindowsServiceAction.Disable);
            }
        }
    }

    private static bool CanRunAction(
        WindowsServiceSnapshot service,
        WindowsServiceAction action)
    {
        WindowsServiceActionState state = WindowsServiceState.GetActionState(service);
        return action switch
        {
            WindowsServiceAction.Start => state.CanStart,
            WindowsServiceAction.Stop => state.CanStop,
            WindowsServiceAction.Restart => state.CanRestart,
            WindowsServiceAction.Disable => state.CanDisable,
            _ => false
        };
    }

    private void OnOpenServicesClick(object? sender, EventArgs eventArgs) =>
        _ = _startProcess("services.msc");

    private void OnMoreClick(object? sender, EventArgs eventArgs)
    {
        ContextMenuEntryBuilder entries = new();
        if (SelectedRow?.Tag is WindowsServiceSnapshot service)
        {
            WindowsServiceActionState state = WindowsServiceState.GetActionState(service);
            if (!_operationPending && state.CanStart)
            {
                AddServiceActionEntry(
                    entries,
                    text: LocalizationManager.Instance[nameof(AppStrings.Services_Start)],
                    WindowsServiceAction.Start,
                    service,
                    ControlMap.ServicesMoreMenu.Start);
            }

            if (!_operationPending && state.CanStop)
            {
                AddServiceActionEntry(
                    entries,
                    text: LocalizationManager.Instance[nameof(AppStrings.Services_Stop)],
                    WindowsServiceAction.Stop,
                    service,
                    ControlMap.ServicesMoreMenu.Stop);
            }

            if (!_operationPending && state.CanRestart)
            {
                AddServiceActionEntry(
                    entries,
                    text: LocalizationManager.Instance[nameof(AppStrings.Services_Restart)],
                    WindowsServiceAction.Restart,
                    service,
                    ControlMap.ServicesMoreMenu.Restart);
            }

            if (!_operationPending && state.CanDisable)
            {
                AddServiceActionEntry(
                    entries,
                    text: LocalizationManager.Instance[nameof(AppStrings.Window_DisableService_Button)],
                    WindowsServiceAction.Disable,
                    service,
                    ControlMap.ServicesMoreMenu.Disable);
            }

            if (entries.Count > 0) entries.AddSeparator();
        }

        entries.Add(new ContextMenuEntry(
            Text: LocalizationManager.Instance[nameof(AppStrings.Common_Refresh)],
            () => RequestRefresh(reportFailure: true, refreshConfiguration: true))
        {
            Node = ControlMap.ServicesMoreMenu.Refresh
        });
        entries.Add(new ContextMenuEntry(Text: LocalizationManager.Instance[nameof(AppStrings.Services_OpenServices)], () => _ = _startProcess("services.msc"))
        {
            Node = ControlMap.ServicesMoreMenu.OpenServices
        });
        ShowActionMenu(_moreButton, ControlMap.ServicesMoreMenu.ID, entries.ToList());
    }

    /// <summary>Adds a More menu entry that runs one action on the selected service.</summary>
    private void AddServiceActionEntry(
        ContextMenuEntryBuilder entries,
        string text,
        WindowsServiceAction action,
        WindowsServiceSnapshot service,
        ControlMapNodeID node) =>
        entries.Add(new ContextMenuEntry(text, () => _ = RunActionAsync(action, service)) { Node = node });

    private static string GetActionLabel(WindowsServiceAction action) => LocalizationManager.Instance[action switch
    {
        WindowsServiceAction.Start => nameof(AppStrings.Services_Start),
        WindowsServiceAction.Stop => nameof(AppStrings.Services_Stop),
        WindowsServiceAction.Restart => nameof(AppStrings.Services_Restart),
        _ => nameof(AppStrings.Window_DisableService_Button)
    }];

    private static string GetFailureTitle(WindowsServiceAction action) => LocalizationManager.Instance[action switch
    {
        WindowsServiceAction.Start => nameof(AppStrings.Services_StartFailed),
        WindowsServiceAction.Stop => nameof(AppStrings.Services_StopFailed),
        WindowsServiceAction.Restart => nameof(AppStrings.Services_RestartFailed),
        _ => nameof(AppStrings.Services_DisableFailed)
    }];

    public override void Dispose()
    {
        if (_disposed) return;

        SetPageActive(false);
        _disposed = true;
        _refreshTimer.Tick -= OnRefreshTimerTick;
        base.Dispose();
    }
}
