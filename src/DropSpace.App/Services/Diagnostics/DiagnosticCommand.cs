using System.Text.Json;

namespace DropSpace.App.Services.Diagnostics;

internal static class DiagnosticCommand
{
    // On Windows the atomically renamed control file can become visible
    // while the producer still holds its rename handle. Only retry that
    // sharing violation, before parsing or acknowledging any command.
    internal static async Task<JsonDocument> ReadAsync(string path)
    {
        const int SharingViolation = unchecked((int)0x80070020);
        string contents;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                contents = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                break;
            }
            catch (IOException error) when (error.HResult == SharingViolation && attempt < 4)
            {
                await Task.Delay(10 << attempt).ConfigureAwait(false);
            }
        }
        return JsonDocument.Parse(contents);
    }
}
