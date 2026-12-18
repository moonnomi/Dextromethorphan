using System.Windows.Interop;
using Dextromethorphan.App.WindowsIntegration;
using Windows.Media;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class SystemMediaNativeActivationTests
{
    [Fact]
    public Task AttachUsesTheRealWindowsFactoryForAHiddenWindow()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // The private test window never publishes metadata, transport state or an enabled session.
                using var hwnd = new HwndSource(new HwndSourceParameters("Media controls activation test")
                {
                    Width = 1, Height = 1, WindowStyle = 0
                });
                try
                {
                    _ = SystemMediaTransportControlsInterop.GetForWindow(hwnd.Handle);
                }
                catch (Exception unavailable) when (unavailable.HResult is
                    unchecked((int)0x80040154) or unchecked((int)0x80070422))
                {
                    // Windows editions without the media components or with a disabled media service.
                    Assert.Skip($"The OS media-controls broker isn't available (0x{unavailable.HResult:X8}).");
                }

                using var service = new SystemMediaTransportService();
                service.Attach(hwnd.Handle);
                Assert.True(service.IsAvailable, service.Error);
                Assert.Null(service.Error);
                result.SetResult();
            }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken);
    }
}
