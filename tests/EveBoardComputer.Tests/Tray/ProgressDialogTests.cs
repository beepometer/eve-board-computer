using System.Windows.Forms;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

[Trait("Platform", "Windows")]
public sealed class ProgressDialogTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("cancel")]
    [InlineData("close")]
    public async Task DownloadDialog_ClosesAfterTheWorkExits(string? action)
    {
        if (!SystemInformation.UserInteractive) return;

        var finished = new TaskCompletionSource<(bool WorkExited, bool Cancelled)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var openDialog = new Thread(() =>
        {
            try
            {
                var workExited = false;
                var cancelled = false;
                using var dialog = new ProgressDialog("Download", async ct =>
                {
                    try
                    {
                        if (action is not null) await Task.Delay(Timeout.Infinite, ct);
                    }
                    finally
                    {
                        cancelled = ct.IsCancellationRequested;
                        workExited = true;
                    }
                }, () => null);
                dialog.Shown += (_, _) =>
                {
                    if (action == "cancel") dialog.Controls.OfType<Button>().Single().PerformClick();
                    if (action == "close") dialog.Close();
                };
                dialog.ShowDialog();
                finished.SetResult((workExited, cancelled));
            }
            catch (Exception ex)
            {
                finished.SetException(ex);
            }
        }) { IsBackground = true };
        openDialog.SetApartmentState(ApartmentState.STA);
        openDialog.Start();

        Assert.Equal((true, action is not null), await finished.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
