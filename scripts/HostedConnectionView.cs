using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DropSpace.App.Services.Media;
using DropSpace.App.Views.Music;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DropSpace.App.Services.Diagnostics;

internal static partial class AgentIntegrationCheck
{
    private static async Task ExerciseConnectionView(ServiceProvider services, FrameworkElement anchor, string output,
        Action<bool, string> check)
    {
        var strings = services.GetRequiredService<IAppStringLocalizer>();
        var service = services.GetRequiredService<AiLyricsService>();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = budget.Token;
        static T Get<T>(object sender, string id) where T : class => (T)sender.GetType()
            .GetField("_" + id, BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(sender)!;
        static void Click(Button button)
        {
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
        }
        static async Task Wait(Func<bool> condition, string stage)
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while(!condition())
            {
                if (DateTime.UtcNow > until) throw new InvalidOperationException("Timed out at " + stage);
                await Task.Delay(20);
            }
        }
        async Task Take(UIElement subject, string name)
        {
            await Task.Delay(220);
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(subject);
            var buffer = await bitmap.GetPixelsAsync();
            var pixels = new byte[buffer.Length];
            using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
            using var encoded = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
            await encoder.FlushAsync();
            encoded.Seek(0);
            using var pngReader = new DataReader(encoded.GetInputStreamAt(0));
            await pngReader.LoadAsync(checked((uint)encoded.Size));
            var array = new byte[encoded.Size];
            pngReader.ReadBytes(array);
            await File.WriteAllBytesAsync(Path.Combine(output, name + ".png"), array);
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                using var socket = await listener.AcceptTcpClientAsync(token);
                var stream = socket.GetStream();
                using var input = new StreamReader(stream, Encoding.UTF8, false, 2048, true);
                var first = await input.ReadLineAsync(token) ?? "";
                var length = 0;
                while (await input.ReadLineAsync(token) is { Length: > 0 } header)
                {
                    if (header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Expected anonymous loopback");
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(header.Split(':')[1]);
                }
                if (length > 0) await input.ReadBlockAsync(new char[length], token);
                var response = first.StartsWith("GET /v1/models ")
                    ? "{\"data\":[{\"id\":\"test-dialog\"},{\"id\":\"test-other\"}]}"
                    : "{\"choices\":[{\"message\":{\"content\":\"日出时末班车开走。\"},\"finish_reason\":\"stop\"}]}";
                var bytes = Encoding.UTF8.GetBytes(response);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\n\r\n"),token);
                await stream.WriteAsync(bytes, token);
            }
        }, token);
        foreach (var source in new[]{ LyricsTranslationSource.LocalService, LyricsTranslationSource.CloudApi })
        {
            var cloud = source == LyricsTranslationSource.CloudApi;
            var view = new TranslationProfileEditor(strings, service.Connections, source, "zh", null);
            var display = view.ShowAsync(anchor.XamlRoot, token);
            var dialog = Get<ContentDialog>(view, "dialog");
            var address = Get<TextBox>(view,"address");
            var preset = Get<ComboBox>(view,"preset");
            var model = Get<ComboBox>(view,"model");
            var list = Get<Button>(view,"list");
            var test = Get<Button>(view,"test");
            var reveal = Get<CheckBox>(view,"reveal");
            var key = Get<PasswordBox>(view,"password");
            var status = Get<TextBlock>(view,"status");
            var scroll = (ScrollViewer)dialog.Content;
            await Wait(() => address.IsLoaded && scroll.ActualHeight > 20, "editor loaded");
            await Task.Delay(340);
            var more = Elements(scroll).OfType<Expander>().Single();
            check(!more.IsExpanded && key.PasswordRevealMode == PasswordRevealMode.Hidden && preset.Items.Count == (cloud ? 7 : 6),
                source + " starts with advanced options folded and key hidden");
            await Take(dialog, "view-" + source);
            check(scroll.ScrollableWidth < 1 && scroll.VerticalScrollMode == ScrollMode.Auto,
                source + " editor fits its actual content viewport horizontally");
            if (cloud)
            {
                key.Password = Guid.NewGuid().ToString("N");
                reveal.IsChecked = true;
                check(key.PasswordRevealMode == PasswordRevealMode.Visible, "Only manual reveal exposes the draft in the native editor");
                preset.SelectedIndex = 1;
                await Task.Delay(80);
                check(key.Password.Length == 0 && key.PasswordRevealMode == PasswordRevealMode.Hidden &&
                    address.Text.StartsWith("https://api.deepseek.com/"), "Preset change clears and masks key");
                key.Password = Guid.NewGuid().ToString("N");
                address.Text = "https://example.invalid/v1";
                check(key.Password.Length == 0, "Retire old credentials in the same dispatcher turn as an address edit");
                key.Password = Guid.NewGuid().ToString("N");
                await Wait(() => Get<Button>(view,"forget").IsEnabled, "wait for native password change event");
                Click(Get<Button>(view,"forget"));
                await Wait(() => key.Password.Length == 0, "remove API key");
                check(!Get<Button>(view,"forget").IsEnabled, "Removing a key keeps the profile editable");
                dialog.Hide();
                check(await display is null, "Closing an unsaved profile discards it");
                continue;
            }
            check(address.Text == "http://localhost:1234/v1", "LM Studio preset");
            preset.SelectedIndex = 1;
            await Wait(() => address.Text == "http://localhost:11434/v1", "Ollama preset");
            preset.SelectedIndex = 5;
            address.Text = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/v1";
            model.Text = "typed-model";
            await Task.Delay(120);
            Click(list);
            await Wait(() => model.Items.Count == 2, "models");
            check(model.Text == "typed-model", "Discovery preserves manually typed model ID");
            model.SelectedIndex = 0;
            await Wait(() => model.Text == "test-dialog", "model selection");
            Click(test);
            await Wait(() => status.Text.Contains("日出"), "test translation");
            await server;
            check(test.IsEnabled && list.IsEnabled, "Model discovery and test translation return controls to idle");
            more.IsExpanded = true;
            await Task.Delay(150);
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            await Take(scroll, "view-advanced");
            check(scroll.ScrollableHeight > 0 && scroll.ScrollableWidth < 1, "All seven advanced fields scroll without horizontal clipping");
            var primary = Elements(dialog).OfType<Button>().FirstOrDefault(b => b.Name == "PrimaryButton");
            Click(primary ?? throw new InvalidOperationException("No dialog primary button"));
            var accepted = await display;
            check(accepted?.Connection.Model == "test-dialog" && !accepted.HasKey, "Native submit returns selected local configuration");
            await Task.Delay(180);
        }
    }
}
