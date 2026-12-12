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
            var deferral = request.GetDeferral();
            try
            {
                if (await read(snapshot) is { } body) request.SetData(body);
            }
            catch (System.Runtime.InteropServices.COMException) { /* The target ended the drag. */ }
            finally { deferral.Complete(); }
        });
    }
}
