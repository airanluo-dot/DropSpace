using DropSpace.Core.Models;
using Windows.ApplicationModel.DataTransfer;

namespace DropSpace.App.Services;

internal static class CardTextDrag
{
    // Use the native text format even if the receiving app asks for data
    // after selection moved or the list was refreshed.
    internal static void SetDeferredText(DataPackage data, DropItem snapshot, Func<DropItem, Task<string?>> read)
    {
        data.SetDataProvider(StandardDataFormats.Text, async request =>
        {
            // The receiving app can close the request before, during or
            // after the read. Keep every native call inside the async boundary.
            try
            {
                var deferral = request.GetDeferral();
                try
                {
                    if (await read(snapshot) is { } body) request.SetData(body);
                }
                finally { deferral.Complete(); }
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException
                or ObjectDisposedException or OperationCanceledException) { }
        });
    }
}
