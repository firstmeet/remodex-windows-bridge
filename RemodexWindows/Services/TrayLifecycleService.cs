using Microsoft.UI.Dispatching;
using RemodexWindows.ViewModels;
using Forms = System.Windows.Forms;

namespace RemodexWindows.Services;

public sealed class TrayLifecycleService : IDisposable
{
    private readonly MainWindow _window;
    private readonly ShellViewModel _viewModel;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _showHideItem;
    private bool _isWindowVisible = true;
    private bool _isExiting;
    private bool _disposed;

    public TrayLifecycleService(MainWindow window, ShellViewModel viewModel)
    {
        _window = window;
        _viewModel = viewModel;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        _showHideItem = new Forms.ToolStripMenuItem("Hide", null, (_, _) => ToggleWindow());

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "Remodex",
            Icon = System.Drawing.SystemIcons.Application,
            ContextMenuStrip = BuildContextMenu(),
            Visible = true,
        };

        _notifyIcon.DoubleClick += (_, _) => ShowWindow();
    }

    public bool IsExiting => _isExiting;

    public void HideWindow()
    {
        if (_disposed || _isExiting || !_isWindowVisible)
        {
            return;
        }

        NativeWindowVisibility.Hide(_window);
        _isWindowVisible = false;
        _showHideItem.Text = "Show";
    }

    public void ShowWindow()
    {
        if (_disposed || _isExiting)
        {
            return;
        }

        _window.Activate();
        NativeWindowVisibility.Show(_window);
        _isWindowVisible = true;
        _showHideItem.Text = "Hide";
    }

    public void ExitApplication()
    {
        if (_disposed)
        {
            return;
        }

        _isExiting = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _window.Close();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }

    private Forms.ContextMenuStrip BuildContextMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_showHideItem);
        menu.Items.Add(new Forms.ToolStripMenuItem("Start bridge", null, (_, _) => EnqueueAsync(() => _viewModel.StartBridgeAsync())));
        menu.Items.Add(new Forms.ToolStripMenuItem("Refresh status", null, (_, _) => EnqueueAsync(() => _viewModel.RefreshAsync())));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit", null, (_, _) => Enqueue(ExitApplication)));
        return menu;
    }

    private void ToggleWindow()
    {
        Enqueue(() =>
        {
            if (_isWindowVisible)
            {
                HideWindow();
            }
            else
            {
                ShowWindow();
            }
        });
    }

    private void Enqueue(Action action)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                action();
            }
            catch (Exception ex)
            {
                StartupDiagnostics.WriteException("TrayLifecycleService.Enqueue", ex);
                _viewModel.ReportCommandError(ex);
            }
        });
    }

    private void EnqueueAsync(Func<Task> action)
    {
        _dispatcherQueue.TryEnqueue(async () =>
        {
            if (_disposed || _isExiting)
            {
                return;
            }

            try
            {
                await action();
            }
            catch (Exception ex)
            {
                StartupDiagnostics.WriteException("TrayLifecycleService.EnqueueAsync", ex);
                _viewModel.ReportCommandError(ex);
            }
        });
    }
}
