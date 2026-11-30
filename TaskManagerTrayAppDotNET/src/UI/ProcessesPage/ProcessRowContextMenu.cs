using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using TaskManagerTrayAppDotNET.Interop;
using TaskManagerTrayAppDotNET.Models;
using TaskManagerTrayAppDotNET.Services;
using TrayAppDotNETCommon.UI.ControlMapping;
using TrayAppDotNETCommon.Visuals;
using TaskManagerGlyphCatalog = TaskManagerTrayAppDotNET.Visuals.GlyphCatalog;

namespace TaskManagerTrayAppDotNET.UI.ProcessesPage;

internal readonly record struct ProcessAffinityTarget(
    ProcessEndTaskItem Process,
    ProcessAffinityInfo Affinity);

/// <summary>Owns transient row menus and dispatches process actions away from the UI thread.</summary>
internal sealed class ProcessRowContextMenuController : IDisposable
{
    // ProcessPriorityMenu rows, top to bottom; Low is the Idle class
    private static readonly (string LabelKey, ProcessPriorityLevel Priority, ControlMapNodeID Node)[] PriorityEntries =
    [
        (nameof(AppStrings.Processes_Priority_Realtime), ProcessPriorityLevel.Realtime, ControlMap.ProcessPriorityMenu.Realtime),
        (nameof(AppStrings.Processes_Priority_High), ProcessPriorityLevel.High, ControlMap.ProcessPriorityMenu.High),
        (nameof(AppStrings.Processes_Priority_AboveNormal), ProcessPriorityLevel.AboveNormal, ControlMap.ProcessPriorityMenu.AboveNormal),
        (nameof(AppStrings.Processes_Priority_Normal), ProcessPriorityLevel.Normal, ControlMap.ProcessPriorityMenu.Normal),
        (nameof(AppStrings.Processes_Priority_BelowNormal), ProcessPriorityLevel.BelowNormal, ControlMap.ProcessPriorityMenu.BelowNormal),
        (nameof(AppStrings.Processes_Priority_Low), ProcessPriorityLevel.Idle, ControlMap.ProcessPriorityMenu.Low)
    ];

    private readonly SettingsPalette _palette;
    private readonly bool _enableRoundedCorners;
    private readonly AppSettings _settings;
    private readonly TryTerminateProcessAction _terminateProcess;
    private readonly Func<IReadOnlyList<ProcessEndTaskItem>, ProcessTerminationBatchAction, Task<ProcessTerminationBatchResult>>
        _executeTermination;
    private readonly Func<ActionConfirmation, Task<bool>> _confirmAction;
    private readonly Action<ProcessEndTaskRequest> _requestEndTask;
    private readonly Action _requestRefresh;
    private readonly Action<string, string> _reportError;
    private readonly Action<ProcessCopyPreviewMode> _setCopyPreview;
    private readonly Action<string, string>? _reportInformation;
    private readonly HashSet<Window> _actionWindows = [];
    private TaskManagerContextMenuWindow? _menuWindow;
    private Window? _owner;
    private PixelPoint _menuPosition;
    private ProcessCopyPreviewMode _hoveredCopyPreview;
    private bool _disposed;

    public ProcessRowContextMenuController(
        SettingsPalette palette,
        bool enableRoundedCorners,
        AppSettings settings,
        TryTerminateProcessAction terminateProcess,
        Func<IReadOnlyList<ProcessEndTaskItem>, ProcessTerminationBatchAction, Task<ProcessTerminationBatchResult>>
            executeTermination,
        Func<ActionConfirmation, Task<bool>> confirmAction,
        Action<ProcessEndTaskRequest> requestEndTask,
        Action requestRefresh,
        Action<string, string> reportError,
        Action<ProcessCopyPreviewMode> setCopyPreview,
        Action<string, string>? reportInformation = null)
    {
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(terminateProcess);
        ArgumentNullException.ThrowIfNull(executeTermination);
        ArgumentNullException.ThrowIfNull(confirmAction);
        ArgumentNullException.ThrowIfNull(requestEndTask);
        ArgumentNullException.ThrowIfNull(requestRefresh);
        ArgumentNullException.ThrowIfNull(reportError);
        ArgumentNullException.ThrowIfNull(setCopyPreview);

        _palette = palette;
        _enableRoundedCorners = enableRoundedCorners;
        _settings = settings;
        _terminateProcess = terminateProcess;
        _executeTermination = executeTermination;
        _confirmAction = confirmAction;
        _requestEndTask = requestEndTask;
        _requestRefresh = requestRefresh;
        _reportError = reportError;
        _setCopyPreview = setCopyPreview;
        _reportInformation = reportInformation;
    }

    /// <summary>Shows a common TADN menu for one immutable process identity at a screen position.</summary>
    public void Show(Window owner, ProcessRowContextMenuRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(owner);

        CloseMenu();
        _owner = owner;
        _menuPosition = request.ScreenPosition;
        List<ContextMenuEntry> entries = BuildMainEntries(request);
        ShowMenu(entries);
    }

    private List<ContextMenuEntry> BuildMainEntries(ProcessRowContextMenuRequest request)
    {
        ProcessTerminationTarget target = request.Target;
        IReadOnlyList<ProcessEndTaskItem> processes = request.EndTaskRequest.Processes;
        // A root-process group row is its root process, except that End task and End task tree end the whole group
        bool isRootProcessGroup = request.GroupKind == ProcessRowGroupKind.RootProcess;
        bool isMultiple = request.IsMultiple && !isRootProcessGroup;
        IReadOnlyList<ProcessEndTaskItem> modifiedProcesses = isRootProcessGroup ? [processes[0]] : processes;
        IReadOnlyList<ProcessEndTaskItem>? subprocesses = isRootProcessGroup ? processes : null;
        ContextMenuEntryBuilder entries = new();
        entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.Processes_Menu_Copy)), () => ExecuteCopy(request.CellCopyText))
        {
            HoverChanged = isHovered => SetCopyPreviewHover(ProcessCopyPreviewMode.Cell, isHovered),
            Node = ControlMap.ProcessRowMenu.Copy
        });
        entries.Add(new ContextMenuEntry(
            Text: isMultiple ? L(nameof(AppStrings.Processes_Menu_CopyRows)) : L(nameof(AppStrings.Processes_Menu_CopyRow)),
            () => ExecuteCopy(request.RowCopyText))
        {
            HoverChanged = isHovered => SetCopyPreviewHover(ProcessCopyPreviewMode.Row, isHovered),
            Node = ControlMap.ProcessRowMenu.CopyRow
        });
        entries.AddSeparator();
        entries.Add(new ContextMenuEntry(
            Text: request.IsMultiple ? L(nameof(AppStrings.Confirm_EndTask_MultipleButton)) : L(nameof(AppStrings.Confirm_EndTask_SingleButton)),
            () => _requestEndTask(request.EndTaskRequest))
        {
            Node = ControlMap.ProcessRowMenu.EndTask
        });
        entries.Add(new ContextMenuEntry(
            Text: request.IsMultiple ? L(nameof(AppStrings.Confirm_EndTaskTree_MultipleButton)) : L(nameof(AppStrings.Confirm_EndTaskTree_SingleButton)),
            () => ExecuteEndProcessTrees(processes))
        {
            Node = ControlMap.ProcessRowMenu.EndProcessTree
        });
        entries.AddSeparator();
        // Mark priority and affinity with the UAC shield when any target needs elevation to modify
        Glyph? elevationGlyph = ProcessesRequireElevationToModify(ResolveModifiedProcesses(modifiedProcesses, subprocesses))
            ? TaskManagerGlyphCatalog.SHIELD
            : null;
        entries.Add(new ContextMenuEntry(
            isMultiple ? L(nameof(AppStrings.Processes_Menu_SetPriorities)) : L(nameof(AppStrings.Processes_Menu_SetPriority)),
            static () => { })
        {
            SubmenuFactory = () => BuildPriorityEntries(modifiedProcesses, subprocesses),
            LeadingGlyph = elevationGlyph,
            Node = ControlMap.ProcessRowMenu.SetPriority,
            SubmenuNode = ControlMap.ProcessPriorityMenu.ID
        });
        entries.Add(new ContextMenuEntry(
            isMultiple ? L(nameof(AppStrings.Processes_Menu_SetAffinities)) : L(nameof(AppStrings.Processes_Menu_SetAffinity)),
            () => ShowAffinityWindow(modifiedProcesses, subprocesses))
        {
            LeadingGlyph = elevationGlyph,
            Node = ControlMap.ProcessRowMenu.SetAffinity
        });
        if (isMultiple)
        {
            // A synthetic group row is named after its leading process, listed first
            if (request.GroupKind == ProcessRowGroupKind.Synthetic)
            {
                entries.AddSeparator();
                entries.Add(CreateOpenFileLocationEntry(target));
            }

            return entries.ToList();
        }

        entries.AddSeparator();
        entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.Processes_Menu_CreateDump)), () => ExecuteCreateMemoryDump(target))
        {
            Node = ControlMap.ProcessRowMenu.CreateMemoryDump
        });
        entries.Add(CreateOpenFileLocationEntry(target));
        entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.Processes_Menu_Properties)), () => ExecuteBackground(
            failureTitle: L(nameof(AppStrings.Processes_Failed_Properties)),
            target,
            ProcessNativeActions.TryOpenProperties)) { Node = ControlMap.ProcessRowMenu.Properties });

        // Window discovery occurs only when the user opens a row menu.
        if (ProcessNativeActions.HasTopLevelWindow(target.ProcessID))
        {
            entries.AddSeparator();
            entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.Processes_Menu_SwitchTo)), () => ExecuteWindowAction(
                failureTitle: L(nameof(AppStrings.Processes_Failed_SwitchTo)),
                target,
                ProcessNativeActions.TrySwitchToWindow)) { Node = ControlMap.ProcessRowMenu.SwitchTo });
            entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.Processes_Menu_BringToFront)), () => ExecuteWindowAction(
                failureTitle: L(nameof(AppStrings.Processes_Failed_BringToFront)),
                target,
                ProcessNativeActions.TryBringWindowToFront)) { Node = ControlMap.ProcessRowMenu.BringToFront });
            entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.Processes_Menu_Minimize)), () => ExecuteWindowAction(
                failureTitle: L(nameof(AppStrings.Processes_Failed_Minimize)),
                target,
                ProcessNativeActions.TryMinimizeWindow)) { Node = ControlMap.ProcessRowMenu.Minimize });
            entries.Add(new ContextMenuEntry(Text: L(nameof(AppStrings.Processes_Menu_Maximize)), () => ExecuteWindowAction(
                failureTitle: L(nameof(AppStrings.Processes_Failed_Maximize)),
                target,
                ProcessNativeActions.TryMaximizeWindow)) { Node = ControlMap.ProcessRowMenu.Maximize });
        }

        return entries.ToList();
    }

    /// <summary>
    /// Returns the processes Set priority and Set affinity change: the row's own, or with Apply to subprocesses on,
    /// every process of a root-process group row. Read when the action runs, so the check row applies at once.
    /// </summary>
    private IReadOnlyList<ProcessEndTaskItem> ResolveModifiedProcesses(
        IReadOnlyList<ProcessEndTaskItem> processes,
        IReadOnlyList<ProcessEndTaskItem>? subprocesses) =>
        subprocesses != null && _settings.ApplyProcessActionsToSubprocesses ? subprocesses : processes;

    private ContextMenuEntry CreateOpenFileLocationEntry(ProcessTerminationTarget target) =>
        new(Text: L(nameof(AppStrings.Processes_Menu_OpenFileLocation)), () => ExecuteBackground(
            failureTitle: L(nameof(AppStrings.Processes_Failed_OpenFileLocation)),
            target,
            ProcessNativeActions.TryOpenFileLocation)) { Node = ControlMap.ProcessRowMenu.OpenFileLocation };

    private void SetCopyPreviewHover(ProcessCopyPreviewMode previewMode, bool isHovered)
    {
        if (isHovered)
        {
            _hoveredCopyPreview = previewMode;
            _setCopyPreview(previewMode);
            return;
        }

        if (_hoveredCopyPreview != previewMode) return;
        _hoveredCopyPreview = ProcessCopyPreviewMode.None;
        _setCopyPreview(ProcessCopyPreviewMode.None);
    }

    private void ClearCopyPreview()
    {
        _hoveredCopyPreview = ProcessCopyPreviewMode.None;
        _setCopyPreview(ProcessCopyPreviewMode.None);
    }

    private void ExecuteCopy(string copyText) => _ = ExecuteCopyAsync(copyText);

    private async Task ExecuteCopyAsync(string copyText)
    {
        Window? owner = _owner;
        if (owner == null || _disposed) return;

        try
        {
            IClipboard? clipboard = owner.Clipboard;
            if (clipboard == null)
                throw new InvalidOperationException("The system clipboard is unavailable.");

            await clipboard.SetTextAsync(copyText);
            await clipboard.FlushAsync();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"Copy failed: {exception}");
            if (!_disposed) _reportError(arg1: L(nameof(AppStrings.Processes_Failed_Copy)), exception.Message);
        }
    }

    /// <summary>Returns true when priority or affinity for any selected process requires elevation.</summary>
    private static bool ProcessesRequireElevationToModify(IReadOnlyList<ProcessEndTaskItem> processes)
    {
        for (int processIndex = 0; processIndex < processes.Count; processIndex++)
        {
            if (ProcessNativeActions.RequiresElevationForModify(processes[processIndex].Target))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Lists the priority levels. With subprocesses, a root-process group row's submenu leads with the Apply to
    /// subprocesses check row, placed above the owner row so the levels still open level with it.
    /// </summary>
    private List<ContextMenuEntry> BuildPriorityEntries(
        IReadOnlyList<ProcessEndTaskItem> processes,
        IReadOnlyList<ProcessEndTaskItem>? subprocesses)
    {
        ProcessPriorityLevel? currentPriority = null;
        if (processes.Count == 1)
        {
            if (!ProcessNativeActions.TryGetPriority(
                    processes[0].Target,
                    out ProcessPriorityLevel selectedPriority,
                    out string errorMessage))
            {
                _reportError(arg1: L(nameof(AppStrings.Processes_Failed_SetPriority)), errorMessage);
                return [];
            }

            currentPriority = selectedPriority;
        }

        ContextMenuEntryBuilder entries = new();
        if (subprocesses != null)
        {
            entries.Add(new ContextMenuEntry(L(nameof(AppStrings.Processes_Menu_ApplyToSubprocesses)), static () => { })
            {
                IsChecked = _settings.ApplyProcessActionsToSubprocesses,
                CheckedChanged = _settings.UpdateApplyProcessActionsToSubprocesses,
                PrecedesSubmenuAnchor = true,
                Node = ControlMap.ProcessPriorityMenu.ApplyToSubprocesses
            });
        }

        foreach ((string label, ProcessPriorityLevel priority, ControlMapNodeID node) in PriorityEntries)
            AddPriorityEntry(entries, L(label), priority, node, currentPriority, processes, subprocesses);
        return entries.ToList();
    }

    private void AddPriorityEntry(
        ContextMenuEntryBuilder entries,
        string label,
        ProcessPriorityLevel priority,
        ControlMapNodeID node,
        ProcessPriorityLevel? currentPriority,
        IReadOnlyList<ProcessEndTaskItem> processes,
        IReadOnlyList<ProcessEndTaskItem>? subprocesses)
    {
        entries.Add(new ContextMenuEntry(
            label,
            () => ExecuteSetPriority(ResolveModifiedProcesses(processes, subprocesses), priority))
        {
            TrailingGlyphMetadata = priority == currentPriority
                ? TaskManagerGlyphCatalog.SELECTED
                : null,
            Node = node
        });
    }

    private void ExecuteEndProcessTrees(IReadOnlyList<ProcessEndTaskItem> processes) =>
        _ = ConfirmAndEndProcessTreesAsync(processes);

    private async Task ConfirmAndEndProcessTreesAsync(IReadOnlyList<ProcessEndTaskItem> processes)
    {
        try
        {
            _ = await ActionConfirmations.RunIfConfirmedAsync(
                ActionConfirmations.EndProcessTree(processes),
                _confirmAction,
                () => ExecuteEndProcessTreesAsync(processes));
        }
        catch (Exception exception)
        {
            TADNLog.Log($"End process tree confirmation failed: {exception}");
        }
    }

    private async Task ExecuteEndProcessTreesAsync(IReadOnlyList<ProcessEndTaskItem> processes)
    {
        if (_disposed) return;

        ProcessTerminationBatchResult result;
        try
        {
            result = await _executeTermination(
                processes,
                selection => ProcessTerminationBatchFunctions.ExecuteTrees(
                    selection,
                    _terminateProcess,
                    ProcessNativeActions.TryTerminateDescendants,
                    CriticalProcessActions.IsTargetGone,
                    CriticalProcessActions.IsTerminationAccessDenied));
        }
        catch (Exception exception)
        {
            TADNLog.Log($"End process trees failed: {exception}");
            if (!_disposed)
            {
                _requestRefresh();
                _reportError(
                    processes.Count > 1 ? L(nameof(AppStrings.Processes_Failed_EndTaskTrees)) : L(nameof(AppStrings.Processes_Failed_EndTaskTree)),
                    exception.Message);
            }

            return;
        }

        if (_disposed) return;
        if (result.RefreshNeeded) _requestRefresh();
        if (string.IsNullOrEmpty(result.ErrorMessage)) return;

        _reportError(
            processes.Count > 1 ? L(nameof(AppStrings.Processes_Failed_EndTaskTrees)) : L(nameof(AppStrings.Processes_Failed_EndTaskTree)),
            result.ErrorMessage);
    }

    private void ExecuteSetPriority(
        IReadOnlyList<ProcessEndTaskItem> processes,
        ProcessPriorityLevel priority) =>
        _ = ConfirmAndSetPriorityAsync(processes, priority);

    private async Task ConfirmAndSetPriorityAsync(
        IReadOnlyList<ProcessEndTaskItem> processes,
        ProcessPriorityLevel priority)
    {
        try
        {
            _ = await ActionConfirmations.RunIfConfirmedAsync(
                ActionConfirmations.SetPriority(processes),
                _confirmAction,
                () =>
                {
                    if (!_disposed) ApplyPriority(processes, priority);
                    return Task.CompletedTask;
                });
        }
        catch (Exception exception)
        {
            TADNLog.Log($"Set priority confirmation failed: {exception}");
        }
    }

    private void ApplyPriority(
        IReadOnlyList<ProcessEndTaskItem> processes,
        ProcessPriorityLevel priority)
    {
        if (ProcessesRequireElevationToModify(processes))
        {
            _ = ExecuteSetPriorityElevatedAsync(processes, priority);
            return;
        }

        if (processes.Count == 1)
        {
            ExecuteBackground(
                failureTitle: L(nameof(AppStrings.Processes_Failed_SetPriority)),
                processes[0].Target,
                (actionTarget, out errorMessage) =>
                    ProcessNativeActions.TrySetPriority(actionTarget, priority, out errorMessage));
            return;
        }

        ExecuteBatchBackground(
            failureTitle: L(nameof(AppStrings.Processes_Failed_SetPriorities)),
            processes,
            (actionTarget, out errorMessage) =>
                ProcessNativeActions.TrySetPriority(actionTarget, priority, out errorMessage),
            refreshOnSuccess: true);
    }

    /// <summary>Applies priority through the elevated broker for targets we cannot modify at medium integrity.</summary>
    private async Task ExecuteSetPriorityElevatedAsync(
        IReadOnlyList<ProcessEndTaskItem> processes,
        ProcessPriorityLevel priority)
    {
        string failureTitle = processes.Count > 1 ? L(nameof(AppStrings.Processes_Failed_SetPriorities)) : L(nameof(AppStrings.Processes_Failed_SetPriority));
        ElevatedActionCoordinator? coordinator = AppServices.ElevatedActions;
        if (coordinator == null)
        {
            _reportError(failureTitle, L(nameof(AppStrings.Processes_ElevatedActionsUnavailable)));
            return;
        }

        try
        {
            List<string> failures = [];
            bool anyServiced = false;
            for (int processIndex = 0; processIndex < processes.Count; processIndex++)
            {
                ProcessEndTaskItem process = processes[processIndex];
                if (CriticalProcessActions.IsTargetGone(process.Target)) continue;

                ElevatedActionResult result = await coordinator.SetPriorityAsync(process.Target, priority);
                if (result.Declined) return;
                if (!result.Serviced)
                {
                    if (!_disposed) _reportError(failureTitle, result.Message);
                    return;
                }

                anyServiced = true;
                if (!result.Success && !CriticalProcessActions.IsTargetGone(process.Target))
                    failures.Add(processes.Count > 1 ? FormatProcessFailure(process, result.Message) : result.Message);
            }

            if (_disposed) return;
            if (anyServiced) _requestRefresh();
            if (failures.Count > 0) _reportError(failureTitle, string.Join(separator: "\n", failures));
        }
        catch (Exception exception)
        {
            // Started fire-and-forget from the menu: an escaped exception would be lost unobserved
            TADNLog.Log($"{failureTitle}: {exception}");
            if (!_disposed) _reportError(failureTitle, exception.Message);
        }
    }

    private void ExecuteCreateMemoryDump(ProcessTerminationTarget target)
    {
        if (ProcessNativeActions.RequiresElevationForDump(target))
        {
            _ = ExecuteCreateMemoryDumpElevatedAsync(target);
            return;
        }

        ExecuteBackground(
            failureTitle: L(nameof(AppStrings.Processes_Failed_CreateDump)),
            () =>
            {
                bool succeeded = ProcessNativeActions.TryCreateMemoryDump(
                    target,
                    out string dumpPath,
                    out string errorMessage);
                return new ProcessActionResult(succeeded, errorMessage, dumpPath);
            },
            refreshOnSuccess: false,
            successTitle: L(nameof(AppStrings.Processes_DumpCreated_Title)));
    }

    /// <summary>Has the elevated broker write the dump for targets we cannot read at medium integrity.</summary>
    private async Task ExecuteCreateMemoryDumpElevatedAsync(ProcessTerminationTarget target)
    {
        string failureTitle = L(nameof(AppStrings.Processes_Failed_CreateDump));
        ElevatedActionCoordinator? coordinator = AppServices.ElevatedActions;
        if (coordinator == null)
        {
            _reportError(failureTitle, L(nameof(AppStrings.Processes_ElevatedActionsUnavailable)));
            return;
        }

        try
        {
            ElevatedActionResult result = await coordinator.CreateDumpAsync(target);
            if (result.Declined || _disposed) return;
            if (!result.Serviced || !result.Success)
            {
                _reportError(failureTitle, result.Message);
                return;
            }

            // On success the message is the path of the dump file this process created for the broker
            _reportInformation?.Invoke(L(nameof(AppStrings.Processes_DumpCreated_Title)), result.Message);
        }
        catch (Exception exception)
        {
            // Started fire-and-forget from the menu: an escaped exception would be lost unobserved
            TADNLog.Log($"{failureTitle}: {exception}");
            if (!_disposed) _reportError(failureTitle, exception.Message);
        }
    }

    private void ExecuteWindowAction(
        string failureTitle,
        ProcessTerminationTarget target,
        TryProcessAction action)
    {
        if (action(target, out string errorMessage)) return;
        _reportError(failureTitle, errorMessage);
    }

    private void ExecuteBackground(
        string failureTitle,
        ProcessTerminationTarget target,
        TryProcessAction action) => ExecuteBackground(
        failureTitle,
        () =>
        {
            bool succeeded = action(target, out string errorMessage);
            return new ProcessActionResult(succeeded, errorMessage);
        });

    private void ExecuteBackground(
        string failureTitle,
        Func<ProcessActionResult> action,
        bool refreshOnSuccess = false,
        string? successTitle = null) =>
        _ = ExecuteBackgroundAsync(failureTitle, action, refreshOnSuccess, successTitle);

    private async Task ExecuteBackgroundAsync(
        string failureTitle,
        Func<ProcessActionResult> action,
        bool refreshOnSuccess,
        string? successTitle)
    {
        ProcessActionResult result;
        try
        {
            result = await Task.Run(action).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            TADNLog.Log($"{failureTitle}: {exception}");
            result = new ProcessActionResult(Succeeded: false, exception.Message);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed) return;
            if (!result.Succeeded)
            {
                _reportError(failureTitle, result.Message);
                return;
            }

            if (refreshOnSuccess) _requestRefresh();
            if (!string.IsNullOrEmpty(successTitle) && _reportInformation != null)
                _reportInformation(successTitle, result.Value);
        });
    }

    private void ExecuteBatchBackground(
        string failureTitle,
        IReadOnlyList<ProcessEndTaskItem> processes,
        TryProcessAction action,
        bool refreshOnSuccess) =>
        _ = ExecuteBatchBackgroundAsync(failureTitle, processes, action, refreshOnSuccess);

    private async Task ExecuteBatchBackgroundAsync(
        string failureTitle,
        IReadOnlyList<ProcessEndTaskItem> processes,
        TryProcessAction action,
        bool refreshOnSuccess)
    {
        BatchActionResult result;
        try
        {
            result = await Task.Run(() =>
            {
                List<string> failures = [];
                bool refreshNeeded = false;
                for (int processIndex = 0; processIndex < processes.Count; processIndex++)
                {
                    ProcessEndTaskItem process = processes[processIndex];
                    if (CriticalProcessActions.IsTargetGone(process.Target))
                    {
                        refreshNeeded = true;
                        continue;
                    }

                    if (action(process.Target, out string errorMessage))
                    {
                        refreshNeeded = true;
                        continue;
                    }

                    if (CriticalProcessActions.IsTargetGone(process.Target))
                    {
                        refreshNeeded = true;
                        continue;
                    }

                    failures.Add(FormatProcessFailure(process, errorMessage));
                }

                return new BatchActionResult(refreshNeeded, string.Join(separator: "\n", failures));
            }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            TADNLog.Log($"{failureTitle}: {exception}");
            result = new BatchActionResult(RefreshNeeded: false, exception.Message);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed) return;
            if (refreshOnSuccess && result.RefreshNeeded) _requestRefresh();
            if (!string.IsNullOrEmpty(result.ErrorMessage))
                _reportError(failureTitle, result.ErrorMessage);
        });
    }

    private static string FormatProcessFailure(ProcessEndTaskItem process, string errorMessage)
    {
        string processName = string.IsNullOrWhiteSpace(process.ProcessName)
            ? F(nameof(AppStrings.Confirm_ProcessIDFormat), process.Target.ProcessID)
            : F(nameof(AppStrings.Processes_ProcessWithPIDFormat), process.ProcessName, process.Target.ProcessID);
        string detail = string.IsNullOrWhiteSpace(errorMessage)
            ? L(nameof(AppStrings.Processes_ActionFailedGeneric))
            : errorMessage;
        return F(nameof(AppStrings.Processes_FailureLineFormat), processName, detail);
    }

    /// <summary>
    /// Opens the affinity editor. With subprocesses, a root-process group row's editor can switch between its root
    /// process and every process of its tree; a subprocess it cannot read is reported if Apply reaches it.
    /// </summary>
    private void ShowAffinityWindow(
        IReadOnlyList<ProcessEndTaskItem> processes,
        IReadOnlyList<ProcessEndTaskItem>? subprocesses)
    {
        // A 64-bit affinity mask only describes one processor group; on a machine with several it would silently
        // move the process into the caller's group, so the dialog explains instead of offering a wrong choice
        if (Kernel32Processor.ProcessorGroupCount > 1)
        {
            _reportError(
                L(nameof(AppStrings.Processes_Affinity_Failed_Title)),
                L(nameof(AppStrings.Processes_Affinity_MultipleGroups_Message)));
            return;
        }

        List<ProcessAffinityTarget> affinityTargets = ReadAffinityTargets(processes, out List<string> failures);
        if (failures.Count > 0)
        {
            _reportError(
                processes.Count > 1 ? L(nameof(AppStrings.Processes_Affinity_FailedMultiple_Title)) : L(nameof(AppStrings.Processes_Affinity_Failed_Title)),
                string.Join(separator: "\n", failures));
            return;
        }

        if (affinityTargets.Count == 0)
        {
            _requestRefresh();
            return;
        }

        Window? owner = _owner;
        if (owner == null) return;

        ProcessAffinitySubprocesses? affinitySubprocesses = null;
        if (subprocesses != null)
        {
            List<ProcessAffinityTarget> subprocessTargets = ReadAffinityTargets(
                subprocesses,
                out List<string> subprocessFailures);
            affinitySubprocesses = new ProcessAffinitySubprocesses(
                subprocessTargets,
                subprocessFailures,
                _settings.ApplyProcessActionsToSubprocesses,
                _settings.UpdateApplyProcessActionsToSubprocesses);
        }

        ProcessAffinityWindow affinityWindow = new(
            affinityTargets,
            affinitySubprocesses,
            _palette,
            _reportError);
        affinityWindow.Closed += OnActionWindowClosed;
        _actionWindows.Add(affinityWindow);
        affinityWindow.Show(owner);
    }

    /// <summary>Reads the affinity of each live process; failures name the process when there are several.</summary>
    private static List<ProcessAffinityTarget> ReadAffinityTargets(
        IReadOnlyList<ProcessEndTaskItem> processes,
        out List<string> failures)
    {
        List<ProcessAffinityTarget> affinityTargets = new(processes.Count);
        failures = [];
        for (int processIndex = 0; processIndex < processes.Count; processIndex++)
        {
            ProcessEndTaskItem process = processes[processIndex];
            if (CriticalProcessActions.IsTargetGone(process.Target)) continue;
            if (ProcessNativeActions.TryGetAffinity(
                    process.Target,
                    out ProcessAffinityInfo affinity,
                    out string errorMessage))
            {
                affinityTargets.Add(new ProcessAffinityTarget(process, affinity));
                continue;
            }

            if (!CriticalProcessActions.IsTargetGone(process.Target))
            {
                failures.Add(processes.Count > 1
                    ? FormatProcessFailure(process, errorMessage)
                    : errorMessage);
            }
        }

        return affinityTargets;
    }

    private static string L(string key) => LocalizationManager.Instance[key];

    private static string F(string key, params object[] arguments) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, L(key), arguments);

    private void ShowMenu(IReadOnlyList<ContextMenuEntry> entries)
    {
        Window? owner = _owner;
        if (owner == null) return;

        CloseMenu();
        TaskManagerContextMenuWindow menuWindow = new TaskManagerContextMenuWindow(
            entries,
            _palette,
            _enableRoundedCorners,
            _settings).MapTo(ControlMap.ProcessRowMenu.ID);
        _menuWindow = menuWindow;
        menuWindow.Closed += OnMenuClosed;
        menuWindow.ShowAt(owner, _menuPosition);
    }

    private void CloseMenu()
    {
        ClearCopyPreview();
        TaskManagerContextMenuWindow? menuWindow = _menuWindow;
        if (menuWindow == null) return;

        _menuWindow = null;
        menuWindow.Closed -= OnMenuClosed;
        menuWindow.Close();
    }

    private void OnMenuClosed(object? sender, EventArgs eventArgs)
    {
        ClearCopyPreview();
        if (sender is TaskManagerContextMenuWindow menuWindow)
            menuWindow.Closed -= OnMenuClosed;
        if (ReferenceEquals(sender, _menuWindow)) _menuWindow = null;
    }

    private void OnActionWindowClosed(object? sender, EventArgs eventArgs)
    {
        if (sender is not Window window) return;
        window.Closed -= OnActionWindowClosed;
        _actionWindows.Remove(window);
    }

#if DEBUG
    /// <summary>Applies current AXAML metrics to open action editors without replacing their input state.</summary>
    internal void ApplyAXAMLResources(TaskManagerWindowResources resources)
    {
        ArgumentNullException.ThrowIfNull(resources);
        foreach (Window actionWindow in _actionWindows)
        {
            if (actionWindow is ProcessAffinityWindow affinityWindow)
                affinityWindow.ApplyAXAMLResources(resources);
        }
    }
#endif

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        CloseMenu();
        Window[] actionWindows = [.. _actionWindows];
        _actionWindows.Clear();
        for (int windowIndex = 0; windowIndex < actionWindows.Length; windowIndex++)
        {
            Window actionWindow = actionWindows[windowIndex];
            actionWindow.Closed -= OnActionWindowClosed;
            actionWindow.Close();
        }

        _owner = null;
    }

    private delegate bool TryProcessAction(
        ProcessTerminationTarget target,
        out string errorMessage);

    private readonly record struct ProcessActionResult(bool Succeeded, string Message, string Value = "")
    {
        public static ProcessActionResult Success { get; } = new(Succeeded: true, string.Empty);
    }

    private readonly record struct BatchActionResult(
        bool RefreshNeeded,
        string ErrorMessage);
}

/// <summary>
/// The subprocess side of a root-process group row's affinity editor: every process of its tree that could be read,
/// the ones that could not, and the persisted Apply to subprocesses choice.
/// </summary>
internal sealed record ProcessAffinitySubprocesses(
    IReadOnlyList<ProcessAffinityTarget> Targets,
    IReadOnlyList<string> ReadFailures,
    bool IsApplied,
    Action<bool> SetApplied);

/// <summary>Nonmodal processor-affinity editor for identity-checked process instances.</summary>
internal sealed class ProcessAffinityWindow : Window
{
    private static string L(string key) => LocalizationManager.Instance[key];

    private static string F(string key, params object[] arguments) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, L(key), arguments);

    private readonly ProcessAffinityTarget[] _ownTargets;
    private readonly ProcessAffinitySubprocesses? _subprocesses;
    private readonly Action<string, string> _reportError;
    private readonly List<CheckBox> _processorChecks = [];
    private readonly SettingsButton _applyButton;
    private ProcessAffinityTarget[] _targets;
    private TextBlock? _explanation;
    private CheckBox? _applyToSubprocesses;
    private bool _isApplying;
#if DEBUG
    private Grid? _root;
    private WrapPanel? _processorPanel;
    private Grid? _actions;
    private SettingsButton? _clearButton;
    private double _axamlWidth;
    private double _axamlHeight;
    private double _axamlMinWidth;
    private double _axamlMinHeight;
#endif

    public ProcessAffinityWindow(
        IReadOnlyList<ProcessAffinityTarget> targets,
        ProcessAffinitySubprocesses? subprocesses,
        SettingsPalette palette,
        Action<string, string> reportError)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(reportError);
        if (targets.Count == 0)
            throw new ArgumentException("At least one process is required.", nameof(targets));

        _ownTargets = [.. targets];
        _subprocesses = subprocesses is { Targets.Count: > 0 } ? subprocesses : null;
        _targets = _subprocesses is { IsApplied: true } ? [.. _subprocesses.Targets] : _ownTargets;
        _reportError = reportError;
        TaskManagerWindowResources resources = TaskManagerWindowResources.Current;
        Width = resources.AxamlProcessAffinity.WindowWidth;
        Height = resources.AxamlProcessAffinity.WindowHeight;
        MinWidth = resources.AxamlProcessAffinity.WindowWidth;
        MinHeight = resources.AxamlProcessAffinity.WindowMinHeight;
#if DEBUG
        _axamlWidth = Width;
        _axamlHeight = Height;
        _axamlMinWidth = MinWidth;
        _axamlMinHeight = MinHeight;
#endif
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = TrayAppDotNETSettingsUI.Brush(palette.Background);
        this.MapTo(ControlMap.ProcessAffinity.ID);
        Content = BuildContent(palette, resources, out _applyButton);
        ApplyTargets();
    }

    private Grid BuildContent(
        SettingsPalette palette,
        TaskManagerWindowResources resources,
        out SettingsButton applyButton)
    {
        Grid root = new()
        {
            Margin = resources.AxamlProcessAffinity.ContentMargin,
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto)
            }
        };
#if DEBUG
        _root = root;
#endif

        TextBlock explanation = TrayAppDotNETSettingsUI.Text(
            text: string.Empty,
            palette,
            resources.AxamlProcessAffinity.ExplanationFontSize);
        explanation.Margin = resources.AxamlProcessAffinity.ExplanationMargin;
        _explanation = explanation;
        root.Children.Add(explanation);

        WrapPanel processorPanel = new()
        {
            Orientation = Orientation.Horizontal,
            ItemWidth = resources.AxamlProcessAffinity.ProcessorItemWidth,
            ItemHeight = resources.AxamlProcessAffinity.ProcessorItemHeight
        };
#if DEBUG
        _processorPanel = processorPanel;
#endif
        // Switching to the subprocesses keeps the same boxes, so they cover every processor either set can use
        ulong availableProcessorMask = 0;
        for (int targetIndex = 0; targetIndex < _ownTargets.Length; targetIndex++)
            availableProcessorMask |= _ownTargets[targetIndex].Affinity.SystemMask;
        if (_subprocesses != null)
        {
            for (int targetIndex = 0; targetIndex < _subprocesses.Targets.Count; targetIndex++)
                availableProcessorMask |= _subprocesses.Targets[targetIndex].Affinity.SystemMask;
        }

        for (int processorIndex = 0; processorIndex < 64; processorIndex++)
        {
            ulong processorBit = 1UL << processorIndex;
            if ((availableProcessorMask & processorBit) == 0) continue;

            CheckBox processorCheck = new()
            {
                Content = F(nameof(AppStrings.Processes_Affinity_CPUFormat), processorIndex),
                Tag = processorIndex,
                Foreground = TrayAppDotNETSettingsUI.Brush(palette.Foreground),
                VerticalAlignment = VerticalAlignment.Center
            };
            processorCheck.MapTo(ControlMap.ProcessAffinity.Processors.Processor);
            _processorChecks.Add(processorCheck);
            processorPanel.Children.Add(processorCheck);
        }

        ScrollViewer processorScroll = new ScrollViewer
        {
            Content = processorPanel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        }.MapTo(ControlMap.ProcessAffinity.Processors.ID);
        Grid.SetRow(processorScroll, value: 1);
        root.Children.Add(processorScroll);

        if (_subprocesses != null)
        {
            CheckBox applyToSubprocesses = new CheckBox
            {
                Content = L(nameof(AppStrings.Processes_Menu_ApplyToSubprocesses)),
                IsChecked = _subprocesses.IsApplied,
                Foreground = TrayAppDotNETSettingsUI.Brush(palette.Foreground),
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = resources.AxamlProcessAffinity.ApplyToSubprocessesMargin
            }.MapTo(ControlMap.ProcessAffinity.ApplyToSubprocesses);
            applyToSubprocesses.IsCheckedChanged += OnApplyToSubprocessesChanged;
            _applyToSubprocesses = applyToSubprocesses;
            Grid.SetRow(applyToSubprocesses, value: 2);
            root.Children.Add(applyToSubprocesses);
        }

        Grid actions = new()
        {
            Margin = resources.AxamlProcessAffinity.ActionsMargin,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto)
            }
        };
        actions.MapTo(ControlMap.ProcessAffinity.Actions.ID);
#if DEBUG
        _actions = actions;
#endif
        SettingsButton selectAllButton = TrayAppDotNETSettingsUI.Button(text: L(nameof(AppStrings.Processes_Affinity_SelectAll)), palette)
            .MapTo(ControlMap.ProcessAffinity.Actions.SelectAll);
        selectAllButton.Click += OnSelectAllClick;
        actions.Children.Add(selectAllButton);
        SettingsButton clearButton = TrayAppDotNETSettingsUI.Button(text: L(nameof(AppStrings.Processes_Affinity_Clear)), palette)
            .MapTo(ControlMap.ProcessAffinity.Actions.Clear);
        clearButton.Margin = new Thickness(
            resources.AxamlProcessAffinity.ActionButtonSpacing,
            top: 0,
            right: 0,
            bottom: 0);
        clearButton.Click += OnClearClick;
#if DEBUG
        _clearButton = clearButton;
#endif
        Grid.SetColumn(clearButton, value: 1);
        actions.Children.Add(clearButton);
        SettingsButton cancelButton = TrayAppDotNETSettingsUI.Button(text: L(nameof(CommonStrings.Common_Cancel)), palette)
            .MapTo(ControlMap.ProcessAffinity.Actions.Cancel);
        cancelButton.Click += OnCancelClick;
        Grid.SetColumn(cancelButton, value: 3);
        actions.Children.Add(cancelButton);
        applyButton = TrayAppDotNETSettingsUI.Button(text: L(nameof(AppStrings.Processes_Affinity_Apply)), palette)
            .MapTo(ControlMap.ProcessAffinity.Actions.Apply);
        applyButton.Margin = new Thickness(
            resources.AxamlProcessAffinity.ActionButtonSpacing,
            top: 0,
            right: 0,
            bottom: 0);
        applyButton.Click += OnApplyClick;
        Grid.SetColumn(applyButton, value: 4);
        actions.Children.Add(applyButton);
        Grid.SetRow(actions, value: 3);
        root.Children.Add(actions);
        return root;
    }

    /// <summary>Shows the title, description and processor states of the processes the window currently edits.</summary>
    private void ApplyTargets()
    {
        Title = _targets.Length == 1
            ? F(nameof(AppStrings.Processes_Affinity_SingleTitleFormat), _targets[0].Process.Target.ProcessID)
            : F(nameof(AppStrings.Processes_Affinity_MultipleTitleFormat), _targets.Length);
        if (_explanation != null)
        {
            _explanation.Text = _targets.Length == 1
                ? L(nameof(AppStrings.Processes_Affinity_SingleDescription))
                : L(nameof(AppStrings.Processes_Affinity_MultipleDescription));
        }

        for (int checkIndex = 0; checkIndex < _processorChecks.Count; checkIndex++)
        {
            CheckBox processorCheck = _processorChecks[checkIndex];
            if (processorCheck.Tag is not int processorIndex) continue;

            ulong processorBit = 1UL << processorIndex;
            bool isSelectedByAny = false;
            bool isSelectedByAll = true;
            for (int targetIndex = 0; targetIndex < _targets.Length; targetIndex++)
            {
                ProcessAffinityInfo affinity = _targets[targetIndex].Affinity;
                if ((affinity.SystemMask & processorBit) == 0) continue;
                bool isSelected = (affinity.ProcessMask & processorBit) != 0;
                isSelectedByAny |= isSelected;
                isSelectedByAll &= isSelected;
            }

            processorCheck.IsThreeState = _targets.Length > 1;
            processorCheck.IsChecked = isSelectedByAll
                ? true
                : isSelectedByAny
                    ? null
                    : false;
        }
    }

    // Switching the processes starts the boxes over from their current affinities
    private void OnApplyToSubprocessesChanged(object? sender, RoutedEventArgs eventArgs)
    {
        if (_subprocesses == null || _applyToSubprocesses == null) return;

        bool isApplied = _applyToSubprocesses.IsChecked == true;
        _targets = isApplied ? [.. _subprocesses.Targets] : _ownTargets;
        ApplyTargets();
        _subprocesses.SetApplied(isApplied);
    }

    /// <summary>Adds the subprocesses the window could not read when Apply covered them.</summary>
    private string AppendUnreadSubprocesses(string errorMessage)
    {
        if (_subprocesses is not { ReadFailures.Count: > 0 } || ReferenceEquals(_targets, _ownTargets))
            return errorMessage;

        string unread = string.Join(separator: "\n", _subprocesses.ReadFailures);
        return string.IsNullOrEmpty(errorMessage) ? unread : errorMessage + "\n" + unread;
    }

#if DEBUG
    /// <summary>Applies current affinity AXAML metrics while retaining checked processors.</summary>
    internal void ApplyAXAMLResources(TaskManagerWindowResources resources)
    {
        ArgumentNullException.ThrowIfNull(resources);

        double nextWidth = resources.AxamlProcessAffinity.WindowWidth;
        double nextHeight = resources.AxamlProcessAffinity.WindowHeight;
        double nextMinWidth = resources.AxamlProcessAffinity.WindowWidth;
        double nextMinHeight = resources.AxamlProcessAffinity.WindowMinHeight;
        if (nextWidth != _axamlWidth) Width = nextWidth;
        if (nextHeight != _axamlHeight) Height = nextHeight;
        if (nextMinWidth != _axamlMinWidth) MinWidth = nextMinWidth;
        if (nextMinHeight != _axamlMinHeight) MinHeight = nextMinHeight;
        _axamlWidth = nextWidth;
        _axamlHeight = nextHeight;
        _axamlMinWidth = nextMinWidth;
        _axamlMinHeight = nextMinHeight;

        _root!.Margin = resources.AxamlProcessAffinity.ContentMargin;
        _explanation!.FontSize = resources.AxamlProcessAffinity.ExplanationFontSize;
        _explanation.Margin = resources.AxamlProcessAffinity.ExplanationMargin;
        _processorPanel!.ItemWidth = resources.AxamlProcessAffinity.ProcessorItemWidth;
        _processorPanel.ItemHeight = resources.AxamlProcessAffinity.ProcessorItemHeight;
        _actions!.Margin = resources.AxamlProcessAffinity.ActionsMargin;
        _clearButton!.Margin = new Thickness(
            resources.AxamlProcessAffinity.ActionButtonSpacing,
            top: 0,
            right: 0,
            bottom: 0);
        _applyButton.Margin = new Thickness(
            resources.AxamlProcessAffinity.ActionButtonSpacing,
            top: 0,
            right: 0,
            bottom: 0);
        if (_applyToSubprocesses != null)
            _applyToSubprocesses.Margin = resources.AxamlProcessAffinity.ApplyToSubprocessesMargin;
    }
#endif

    private void OnSelectAllClick(object? sender, EventArgs eventArgs)
    {
        for (int checkIndex = 0; checkIndex < _processorChecks.Count; checkIndex++)
            _processorChecks[checkIndex].IsChecked = true;
    }

    private void OnClearClick(object? sender, EventArgs eventArgs)
    {
        for (int checkIndex = 0; checkIndex < _processorChecks.Count; checkIndex++)
            _processorChecks[checkIndex].IsChecked = false;
    }

    private void OnCancelClick(object? sender, EventArgs eventArgs) => Close();

    private void OnApplyClick(object? sender, EventArgs eventArgs) => _ = ApplyAsync();

    private async Task ApplyAsync()
    {
        if (_isApplying) return;

        ulong[] selectedMasks = new ulong[_targets.Length];
        for (int targetIndex = 0; targetIndex < _targets.Length; targetIndex++)
            selectedMasks[targetIndex] = _targets[targetIndex].Affinity.ProcessMask;
        for (int checkIndex = 0; checkIndex < _processorChecks.Count; checkIndex++)
        {
            CheckBox processorCheck = _processorChecks[checkIndex];
            if (processorCheck is not { Tag: int processorIndex }
                || !processorCheck.IsChecked.HasValue)
                continue;

            ulong processorBit = 1UL << processorIndex;
            for (int targetIndex = 0; targetIndex < _targets.Length; targetIndex++)
            {
                if ((_targets[targetIndex].Affinity.SystemMask & processorBit) == 0) continue;
                if (processorCheck.IsChecked.Value)
                    selectedMasks[targetIndex] |= processorBit;
                else
                    selectedMasks[targetIndex] &= ~processorBit;
            }
        }

        for (int targetIndex = 0; targetIndex < _targets.Length; targetIndex++)
        {
            selectedMasks[targetIndex] &= _targets[targetIndex].Affinity.SystemMask;
            if (selectedMasks[targetIndex] != 0) continue;

            _reportError(
                _targets.Length > 1 ? L(nameof(AppStrings.Processes_Affinity_FailedMultiple_Title)) : L(nameof(AppStrings.Processes_Affinity_Failed_Title)),
                L(nameof(AppStrings.Processes_Affinity_SelectAtLeastOne)));
            return;
        }

        _isApplying = true;
        _applyButton.IsEnabled = false;
        // The processes being applied to must not change under the running Apply
        if (_applyToSubprocesses != null) _applyToSubprocesses.IsEnabled = false;
        try
        {
            string failureTitle = _targets.Length > 1 ? L(nameof(AppStrings.Processes_Affinity_FailedMultiple_Title)) : L(nameof(AppStrings.Processes_Affinity_Failed_Title));
            if (AffinityTargetsRequireElevation())
            {
                string? elevatedError = await ApplyAffinitiesElevatedAsync(selectedMasks);
                if (elevatedError == null) return; // user declined elevation; leave the window open
                if (elevatedError.Length > 0)
                {
                    _reportError(failureTitle, AppendUnreadSubprocesses(elevatedError));
                    return;
                }

                ReportUnreadSubprocesses(failureTitle);
                Close();
                return;
            }

            string errorMessage = await Task.Run(() => ApplyAffinities(selectedMasks));
            if (!string.IsNullOrEmpty(errorMessage))
            {
                _reportError(failureTitle, AppendUnreadSubprocesses(errorMessage));
                return;
            }

            ReportUnreadSubprocesses(failureTitle);
            Close();
        }
        catch (Exception exception)
        {
            TADNLog.Log($"Set affinities failed: {exception}");
            _reportError(
                _targets.Length > 1 ? L(nameof(AppStrings.Processes_Affinity_FailedMultiple_Title)) : L(nameof(AppStrings.Processes_Affinity_Failed_Title)),
                exception.Message);
        }
        finally
        {
            _isApplying = false;
            if (IsVisible)
            {
                _applyButton.IsEnabled = true;
                if (_applyToSubprocesses != null) _applyToSubprocesses.IsEnabled = true;
            }
        }
    }

    /// <summary>After an otherwise successful Apply, names the subprocesses it could not reach.</summary>
    private void ReportUnreadSubprocesses(string failureTitle)
    {
        string unread = AppendUnreadSubprocesses(string.Empty);
        if (unread.Length > 0) _reportError(failureTitle, unread);
    }

    private bool AffinityTargetsRequireElevation()
    {
        for (int targetIndex = 0; targetIndex < _targets.Length; targetIndex++)
        {
            if (ProcessNativeActions.RequiresElevationForModify(_targets[targetIndex].Process.Target))
                return true;
        }

        return false;
    }

    /// <summary>Applies affinity through the elevated broker; returns null when the user declines elevation.</summary>
    private async Task<string?> ApplyAffinitiesElevatedAsync(ulong[] selectedMasks)
    {
        ElevatedActionCoordinator? coordinator = AppServices.ElevatedActions;
        if (coordinator == null) return L(nameof(AppStrings.Processes_ElevatedActionsUnavailable));

        List<string> failures = [];
        for (int targetIndex = 0; targetIndex < _targets.Length; targetIndex++)
        {
            ProcessAffinityTarget target = _targets[targetIndex];
            if (CriticalProcessActions.IsTargetGone(target.Process.Target)) continue;

            ElevatedActionResult result = await coordinator.SetAffinityAsync(target.Process.Target, selectedMasks[targetIndex]);
            if (result.Declined) return null;
            if (!result.Serviced) return result.Message;
            if (!result.Success && !CriticalProcessActions.IsTargetGone(target.Process.Target))
                failures.Add(_targets.Length > 1 ? FormatAffinityFailure(target.Process, result.Message) : result.Message);
        }

        return string.Join(separator: "\n", failures);
    }

    private string ApplyAffinities(ulong[] selectedMasks)
    {
        List<string> failures = [];
        for (int targetIndex = 0; targetIndex < _targets.Length; targetIndex++)
        {
            ProcessAffinityTarget target = _targets[targetIndex];
            if (CriticalProcessActions.IsTargetGone(target.Process.Target)) continue;
            if (ProcessNativeActions.TrySetAffinity(
                    target.Process.Target,
                    selectedMasks[targetIndex],
                    out string errorMessage))
                continue;
            if (CriticalProcessActions.IsTargetGone(target.Process.Target)) continue;

            failures.Add(_targets.Length > 1
                ? FormatAffinityFailure(target.Process, errorMessage)
                : errorMessage);
        }

        return string.Join(separator: "\n", failures);
    }

    private static string FormatAffinityFailure(ProcessEndTaskItem process, string errorMessage)
    {
        string processName = string.IsNullOrWhiteSpace(process.ProcessName)
            ? F(nameof(AppStrings.Confirm_ProcessIDFormat), process.Target.ProcessID)
            : F(nameof(AppStrings.Processes_ProcessWithPIDFormat), process.ProcessName, process.Target.ProcessID);
        string detail = string.IsNullOrWhiteSpace(errorMessage)
            ? L(nameof(AppStrings.Processes_Affinity_FailedGeneric))
            : errorMessage;
        return F(nameof(AppStrings.Processes_FailureLineFormat), processName, detail);
    }
}
