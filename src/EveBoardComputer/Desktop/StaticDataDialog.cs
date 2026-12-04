using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using static EveBoardComputer.Desktop.BoardControls;
using static EveBoardComputer.Desktop.SettingsControls;

namespace EveBoardComputer.Desktop;

internal sealed class DownloadOperation : IDisposable
{
    private readonly CancellationTokenSource _stop;
    internal Task Work { get; }
    internal bool Cancelling => _stop.IsCancellationRequested;

    internal DownloadOperation(Func<CancellationToken, Task> download, CancellationToken stop)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Work = Task.Run(() => download(_stop.Token), _stop.Token);
    }

    internal bool RequestClose()
    {
        if (Work.IsCompleted) return true;
        _stop.Cancel();
        return false;
    }

    public void Dispose() => _stop.Dispose();
}

internal sealed class StaticDataDialog : Window
{
    private readonly TextBlock _status = Caption("Starting…", Ink);
    private readonly ProgressBar _progress = new() { Height = 14, IsIndeterminate = true };
    private readonly Button _cancel;
    private DownloadOperation? _operation;

    internal StaticDataDialog()
    {
        Title = "Static data";
        Width = 440; Height = 130;
        CanResize = false;
        Background = Back; Foreground = Ink; FontFamily = Font; FontSize = Body;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _cancel = Button("Cancel", Close, width: 80, height: 30);
        _cancel.HorizontalAlignment = HorizontalAlignment.Right;
        _status.MinHeight = 36;
        _progress.Margin = new Thickness(0, 6, 0, 14);
        Content = new Border { Padding = new Thickness(16), Child = Column(_status, _progress, _cancel) };
        Closing += (_, args) =>
        {
            if (_operation?.RequestClose() != false) return;
            args.Cancel = true;
            ShowCancellation();
        };
    }

    internal void Present(string? progress, int? percent)
    {
        if (progress is not null) _status.Text = progress;
        _progress.IsIndeterminate = percent is null;
        if (percent is { } value) _progress.Value = value;
    }

    internal async Task RunAsync(Window owner, Func<CancellationToken, Task> work, Func<(string? Text, int? Percent)> progress,
        CancellationToken stop)
    {
        Opened += Begin;
        await ShowDialog(owner);

        async void Begin(object? sender, EventArgs args)
        {
            Opened -= Begin;
            using var operation = new DownloadOperation(work, stop);
            _operation = operation;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (_, _) =>
            {
                if (operation.Cancelling) ShowCancellation();
                else
                {
                    var (text, percent) = progress();
                    Present(text, percent);
                }
            };
            timer.Start();
            try
            {
                await operation.Work;
                if (!operation.Cancelling && IsVisible)
                {
                    _cancel.IsEnabled = false;
                    Present("Done.", 100);
                    await Task.Delay(600);
                }
                if (IsVisible) Close();
            }
            catch (OperationCanceledException) when (operation.Cancelling)
            {
                if (IsVisible) Close();
            }
            catch (Exception ex)
            {
                if (operation.Cancelling && IsVisible) Close();
                else if (IsVisible)
                {
                    Present($"Static data failed · {ex.Message}", 0);
                    _progress.IsVisible = false;
                    ScrollViewer.SetVerticalScrollBarVisibility(_status, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
                    SizeToContent = SizeToContent.Height;
                    _cancel.Content = "Close";
                    _cancel.IsEnabled = true;
                }
            }
            finally
            {
                timer.Stop();
                _operation = null;
            }
        }
    }

    private void ShowCancellation()
    {
        _status.Text = "Cancelling…";
        _cancel.IsEnabled = false;
    }
}
