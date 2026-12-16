using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DropSpace.App.ViewModels;
using DropSpace.App.Views;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Agent;
using DropSpace.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.App.Services.Diagnostics;

internal static partial class AgentIntegrationCheck
{
    private sealed record SettingsShell(string Section, string? Selected, string? Content, string[] Items);

    private static IEnumerable<FrameworkElement> Elements(DependencyObject root)
    {
        if (root is FrameworkElement element) yield return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Elements(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static SettingsShell ObserveSettings(MainPage page, MainViewModel main)
    {
        page.UpdateLayout();
        var settings = (ContentControl)page.FindName("SettingsPages");
        var navigation = Elements((DependencyObject)settings.Content).OfType<NavigationView>().First();
        var contentHost = ((Grid)navigation.Content).Children.OfType<ContentControl>().Single();
        var scroll = (ScrollViewer)contentHost.Content;
        string? content = null;
        if (settings.Visibility == Visibility.Visible && scroll.IsLoaded)
        {
            var ids = Elements(scroll).Where(e => e.Visibility == Visibility.Visible && e.IsLoaded && e.ActualHeight > 0)
                .Select(e => string.IsNullOrEmpty(e.Name) ? AutomationProperties.GetAutomationId(e) : e.Name).ToHashSet();
            content = ids.Contains("RelayChooseDirectory") ? "Relay" : ids.Contains("DeviceHandoffToggle") ? "Devices" :
                ids.Contains("LanguageCombo") ? "General" : ids.Contains("AboutReleaseHistory") ? "About" : null;
        }
        return new(main.CurrentSection, (navigation.SelectedItem as NavigationViewItem)?.Tag as string, content,
            navigation.MenuItems.OfType<NavigationViewItem>().Select(i => (string)i.Tag).ToArray());
    }

    private static async Task<SettingsShell> PresentedSettingsAsync(MainPage page, MainViewModel main)
    {
        // NavigationView selection can precede the next XAML Loaded/layout pass.
        // Observe the actual page controls; never advance navigation from the probe.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var shell = ObserveSettings(page, main);
        while (shell.Section == "Settings" && (shell.Content is null || shell.Selected != shell.Content) &&
               clock.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(16);
            shell = ObserveSettings(page, main);
        }
        return shell;
    }

    private static async Task CheckSettingsNavigationAsync(ServiceProvider services, MainPage page, MainViewModel main,
        HttpClient http, IAppAgentHost host, Func<string, object, Task<JsonElement>> execute,
        Action<Action<string>?> beforeOpen, string output)
    {
        var results = new List<object>();
        var failures = new List<string>();
        var editor = services.GetRequiredService<NativeSettingsEditor>();
        var store = services.GetRequiredService<ISettingsService>();
        var grant = await host.CreateBindingAsync("Native settings navigation HTTP check", AgentAccess.Full);
        try
        {
            using var pair = await http.PostAsJsonAsync(new Uri(host.Endpoint!, "v1/pair"),
                new { bindingId = grant.BindingId, pairingKey = grant.PairingKey });
            pair.EnsureSuccessStatusCode();
            var token = (await pair.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bearerToken").GetString();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            async Task Observe(string name, Func<SettingsShell, bool> expected, object? protocol = null)
            {
                var actual = await PresentedSettingsAsync(page, main);
                var passed = expected(actual);
                results.Add(new { name, passed, protocol, actual });
                if (!passed) failures.Add(name);
            }
            static bool Displayed(SettingsShell s, string key) =>
                s.Section == "Settings" && s.Selected == key && s.Content == key;
            static bool Listed(SettingsShell s, string key) => s.Items.Contains(key);
            async Task Open(string target, string scenario, string expected, Func<SettingsShell, bool>? extra = null)
            {
                var request = new { command = "settings.open", arguments = new { page = target } };
                using var reply = await http.PostAsJsonAsync(new Uri(host.Endpoint!, "v1/execute"), request);
                var body = await reply.Content.ReadFromJsonAsync<JsonElement>();
                var completed = reply.StatusCode == System.Net.HttpStatusCode.OK && body.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("status", out var status) && status.GetString() == "completed";
                await Observe(scenario, s => completed && Displayed(s, expected) && (extra?.Invoke(s) ?? true),
                    new { method = "POST", path = "/v1/execute", request, status = (int)reply.StatusCode, body });
            }
            async Task Preferences(string label)
            {
                var saved = await store.LoadAsync();
                await Observe(label, _ => !saved.ShowFileRelaySettingsPage && !saved.ShowDeviceSharingSettingsPage &&
                    !saved.RecentFiles.HasEnabledDirectories() && !saved.HasEnabledSharing());
            }

            await execute("settings.open", new { page = "General" });
            await Observe("default", s => Displayed(s, "General") && !Listed(s, "Relay") && !Listed(s, "Devices"));
            await Preferences("preferences before explicit navigation");
            await Open("Relay", "open hidden Relay", "Relay", s => !Listed(s, "Devices") &&
                Array.IndexOf(s.Items, "Relay") == Array.IndexOf(s.Items, "DLC") + 1 &&
                Array.IndexOf(s.Items, "Relay") == Array.IndexOf(s.Items, "Agents") - 1);
            await Open("Relay", "repeat Relay", "Relay", s => s.Items.Count(k => k == "Relay") == 1);
            await execute("settings.patch", new { patch = new { retentionDays = 31 } });
            await Observe("unrelated settings refresh", s => Displayed(s, "Relay") && Listed(s, "Relay"));
            await Open("Devices", "replace Relay with Devices", "Devices", s => !Listed(s, "Relay") &&
                Array.IndexOf(s.Items, "Devices") == Array.IndexOf(s.Items, "DLC") + 1 &&
                Array.IndexOf(s.Items, "Devices") == Array.IndexOf(s.Items, "Agents") - 1);
            await Open("Devices", "repeat Devices", "Devices", s => s.Items.Count(k => k == "Devices") == 1);
            await execute("settings.patch", new { patch = new { retentionDays = 32 } });
            await Observe("refresh Devices", s => Displayed(s, "Devices") && !Listed(s, "Relay"));
            await Preferences("explicit navigation has no persisted side effects");

            foreach (var denied in new[] { "NotAPage", "Agents" })
            {
                using var reply = await http.PostAsJsonAsync(new Uri(host.Endpoint!, "v1/execute"),
                    new { command = "settings.open", arguments = new { page = denied } });
                var body = await reply.Content.ReadFromJsonAsync<JsonElement>();
                await Observe("reject " + denied, s => (int)reply.StatusCode == 400 &&
                    body.GetProperty("error").GetProperty("code").GetString() == "invalid_arguments" && Displayed(s, "Devices"),
                    new { status = (int)reply.StatusCode, body });
            }
            await execute("windows.navigate", new { section = "Space" });
            await Observe("leave Settings", s => s.Section == "Space" && s.Content is null && s.Selected == "General" &&
                !Listed(s, "Relay") && !Listed(s, "Devices"));
            await Open("Relay", "reopen from Space", "Relay");
            await Open("General", "switch subpage", "General", s => !Listed(s, "Relay"));
            await editor.UpdateAsync(s => s with { ShowFileRelaySettingsPage = true });
            await Open("Relay", "open manually shown Relay", "Relay");
            await Open("Devices", "manual Relay survives leaving it", "Devices", s => Listed(s, "Relay"));
            await editor.UpdateAsync(s => s with { ShowFileRelaySettingsPage = false });
            await Observe("hide manual Relay while Devices is temporary", s => Displayed(s, "Devices") && !Listed(s, "Relay"));

            // Apply persisted feature settings to the native view without starting LAN sharing in the fixture.
            async Task Sharing(bool enabled)
            {
                var saved = await store.UpdateAsync(s => s with { EnableNearbySharing = enabled });
                BetaUiDiagnosticFixture.ApplySettings(main, saved);
            }
            await Sharing(true);
            await Open("General", "promoted Devices survives switching away", "General", s => Listed(s, "Devices"));
            ToggleSwitch GeneralSwitch(string id) => Elements((DependencyObject)((ContentControl)page.FindName("SettingsPages")).Content)
                .OfType<ToggleSwitch>().Single(t => AutomationProperties.GetAutomationId(t) == id);
            await Observe("feature locks Devices", _ => !GeneralSwitch("ShowDeviceSharingSettingsPage").IsEnabled && main.Settings.ShowDeviceSharingSettingsPage);
            await Sharing(false);
            await Observe("feature unlocks Devices", _ => GeneralSwitch("ShowDeviceSharingSettingsPage").IsEnabled);
            await Open("Devices", "open persistent Devices", "Devices");
            await editor.UpdateAsync(s => s with { ShowDeviceSharingSettingsPage = false });
            await Observe("General fallback after hiding persistent selection", s => Displayed(s, "General") && !Listed(s, "Devices"));

            var watched = Directory.CreateDirectory(Path.Combine(output, "watched")).FullName;
            var recent = services.GetRequiredService<IRecentItemsService>();
            await recent.AddDirectoryAsync(watched);
            await WaitForRelayAsync(true);
            await Observe("enabled relay is visible and locked", s => Listed(s, "Relay") && !GeneralSwitch("ShowFileRelaySettingsPage").IsEnabled);
            await recent.SetDirectoryPausedAsync(watched, true);
            await WaitForRelayAsync(false);
            await Observe("pausing the last folder unlocks Relay", s => Listed(s, "Relay") && GeneralSwitch("ShowFileRelaySettingsPage").IsEnabled);
            await recent.RemoveDirectoryAsync(watched);
            await editor.UpdateAsync(s => s with { ShowFileRelaySettingsPage = false });
            await Open("Relay", "temporary Relay after unlocking", "Relay");
            var nav = Elements((DependencyObject)((ContentControl)page.FindName("SettingsPages")).Content)
                .OfType<NavigationView>().First();
            nav.SelectedItem = nav.MenuItems.OfType<NavigationViewItem>().Single(i => Equals(i.Tag, "General"));
            await Observe("native subpage selection retires temporary Relay", s => Displayed(s, "General") && !Listed(s, "Relay"));

            async Task WaitForRelayAsync(bool active)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (main.Settings.RecentFiles.HasEnabledDirectories() != active) await Task.Delay(20, deadline.Token);
            }

            Task? replacement = null;
            beforeOpen(key =>
            {
                if (key == "Relay") editor.QueueEdit("settings-navigation-race", settings =>
                {
                    replacement = page.OpenSettingsPageAsync("About");
                    return settings;
                });
            });
            await Open("Relay", "superseded request cannot reveal Relay", "About", s => replacement?.IsCompletedSuccessfully == true && !Listed(s, "Relay"));
            beforeOpen(null);
            await Open("Devices", "temporary page at shutdown", "Devices", s => !Listed(s, "Relay"));
            await Preferences("preferences at shutdown");
        }
        catch (Exception error)
        {
            failures.Add(error.Message);
            throw;
        }
        finally
        {
            beforeOpen(null);
            http.DefaultRequestHeaders.Authorization = null;
            await host.RevokeAsync(grant.BindingId);
            await File.WriteAllTextAsync(Path.Combine(output, "settings-navigation.json"),
                JsonSerializer.Serialize(new { passed = failures.Count == 0, results, failures }, new JsonSerializerOptions { WriteIndented = true }));
        }
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(", ", failures));
    }
}
