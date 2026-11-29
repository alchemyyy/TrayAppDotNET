using Avalonia.Threading;

namespace TrayAppDotNETCommon.UI.Tray;

/// <summary>
/// Runs tray icon rendering off the UI thread with latest-request-wins semantics. One render, or the UI-thread apply of
/// its icon, runs at a time; requests made meanwhile collapse into the newest, which starts once the apply finishes.
/// </summary>
public sealed class TrayIconRenderQueue : IThreadPoolWorkItem, IDisposable
{
    private readonly Action<string>? _log;
    private readonly Action _applyRenderedIcon;
    private readonly Lock _gate = new();
    private Func<NativeIcon?>? _pendingRender;
    private Action<NativeIcon>? _pendingApply;
    private int _requestVersion;
    private bool _isRunning;

    // Written on the render thread before the icon is posted to the UI thread, which reads them
    private NativeIcon? _renderedIcon;
    private Action<NativeIcon>? _renderedApply;
    private int _renderedVersion;
    private volatile bool _disposed;

    public TrayIconRenderQueue(Action<string>? log = null)
    {
        _log = log;
        _applyRenderedIcon = ApplyRenderedIcon;
    }

    /// <summary>
    /// Queues a render operation and applies the completed icon on the UI thread.
    /// </summary>
    public void Request(Func<NativeIcon?> render, Action<NativeIcon> apply)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentNullException.ThrowIfNull(apply);
        if (_disposed) return;

        lock (_gate)
        {
            _requestVersion++;
            _pendingRender = render;
            _pendingApply = apply;
            if (_isRunning) return;

            _isRunning = true;
        }

        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        Func<NativeIcon?>? render;
        Action<NativeIcon>? apply;
        int requestVersion;
        lock (_gate)
        {
            render = _pendingRender;
            apply = _pendingApply;
            requestVersion = _requestVersion;
            _pendingRender = null;
            _pendingApply = null;
            if (render == null || apply == null || _disposed)
            {
                _isRunning = false;
                return;
            }
        }

        NativeIcon? icon = null;
        try
        {
            icon = render();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"TrayIconRenderQueue.Render: {ex.Message}");
        }

        if (icon != null && !IsCurrent(requestVersion))
        {
            icon.Dispose();
            icon = null;
        }

        if (icon == null)
        {
            RunNextOrStop();
            return;
        }

        _renderedIcon = icon;
        _renderedApply = apply;
        _renderedVersion = requestVersion;
        try
        {
            Dispatcher.UIThread.Post(_applyRenderedIcon, DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            _renderedIcon = null;
            _renderedApply = null;
            icon.Dispose();
            _log?.Invoke($"TrayIconRenderQueue.Apply: {ex.Message}");
            lock (_gate) _isRunning = false;
        }
    }

    private void ApplyRenderedIcon()
    {
        NativeIcon icon = _renderedIcon!;
        Action<NativeIcon> apply = _renderedApply!;
        _renderedIcon = null;
        _renderedApply = null;
        try
        {
            if (IsCurrent(_renderedVersion))
                apply(icon);
            else
                icon.Dispose();
        }
        catch (Exception ex)
        {
            icon.Dispose();
            _log?.Invoke($"TrayIconRenderQueue.Apply: {ex.Message}");
        }

        RunNextOrStop();
    }

    // Starts the newest request made during the finished render, or goes idle
    private void RunNextOrStop()
    {
        lock (_gate)
        {
            if (_pendingRender == null || _disposed)
            {
                _isRunning = false;
                return;
            }
        }

        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    private bool IsCurrent(int requestVersion)
    {
        if (_disposed) return false;

        lock (_gate) return _requestVersion == requestVersion;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            _requestVersion++;
            _pendingRender = null;
            _pendingApply = null;
        }
    }
}
