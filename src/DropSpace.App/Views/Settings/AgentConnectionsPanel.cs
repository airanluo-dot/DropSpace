using DropSpace.App.Services.Agent;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Agent;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Views.Settings;

/// <summary>Local authorization ownership stays in the native App, outside the Agent command API.</summary>
public sealed class AgentConnectionsPanel : StackPanel
{
    private readonly IAppAgentHost _host;
    private readonly AgentSkillPackageService _skill;
    private readonly IAppStringLocalizer _strings;
    private readonly AgentAccessPicker _picker;
    private CancellationTokenSource? _lifetime;
    private readonly TextBox _name = new() { MaxLength = 64, MinWidth = 240 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _invitationStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _bindings = new() { Spacing = 16 };
    private readonly Button _create = new();
    private readonly Button _copy = new() { IsEnabled = false };
    private AppAgentPairingInvitation? _invitation;
    private bool _loaded, _busy;

    public AgentConnectionsPanel(IAppAgentHost host, AgentSkillPackageService skill, IAppStringLocalizer strings, Func<string, Task> copyInvitation)
    {
        _host = host; _skill = skill; _strings = strings; Spacing = 10;
        Children.Add(SettingsLayout.Heading(strings.Get("AgentConnectionsTitle")));
        Children.Add(new TextBlock { Text = strings.Get("AgentConnectionsDescription"), TextWrapping = TextWrapping.Wrap });
        _status.Style = (Style)Application.Current.Resources["DropSpaceSecondaryTextStyle"];
        Children.Add(_status);
        Children.Add(_bindings);
        _picker = new AgentAccessPicker(strings, AgentAccess.None);
        _picker.Changed += (_, _) => UpdateCreate();
        _name.TextChanged += (_, _) => UpdateCreate();
        AutomationProperties.SetLiveSetting(_notice, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _name.PlaceholderText = strings.Get("AgentNamePlaceholder");
        AutomationProperties.SetAutomationId(_name, "AgentBindingName");
        _create.Content = strings.Get("AgentCreateKey"); _copy.Content = strings.Get("AgentCopyInstallPrompt");
        AutomationProperties.SetAutomationId(_create, "AgentCreateBinding");
        AutomationProperties.SetAutomationId(_copy, "AgentCopyInstallPrompt");
        Children.Add(_name);
        Children.Add(SettingsLayout.Card(_picker));
        var buttons = new DownloadActionPanel();
        buttons.Children.Add(_create); buttons.Children.Add(_copy); Children.Add(buttons);
        Children.Add(_invitationStatus); Children.Add(_notice);
        Children.Add(new TextBlock { Text = strings.Get("AgentRevocationDescription"), TextWrapping = TextWrapping.Wrap, Opacity = .75 });
        _create.Click += async (_, _) => await RunAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(_name.Text)) throw new ArgumentException(strings.Get("AgentNameRequired"));
            _invitation = await _host.CreateBindingAsync(_name.Text.Trim(), _picker.Access);
            _picker.Set(AgentAccess.None);
            _name.Text = string.Empty;
        });
        _copy.Click += async (_, _) => await RunAsync(async () =>
        {
            var invitation = _invitation;
            if (invitation is null || invitation.ExpiresAtUtc <= DateTimeOffset.UtcNow) return;
            var prompt = await _skill.CreateInstallPromptAsync(invitation, _host.DiscoveryFilePath);
            if (_invitation != invitation || !_host.Bindings.Any(binding => binding.Id == invitation.BindingId && binding.State == AppAgentBindingState.Pending))
                throw new InvalidOperationException(strings.Get("AgentInvitationExpired"));
            await copyInvitation(prompt);
            _notice.Text = strings.Get("AgentPromptCopied");
        });
        Loaded += async (_, _) =>
        {
            _lifetime = new();
            _loaded = true; _host.Changed += OnChanged;
            await RunAsync(() => _host.StartAsync());
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _host.Changed -= OnChanged;
            _invitation = null;
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
        };
    }

    private void UpdateCreate() => _create.IsEnabled = !_busy && _host.ErrorCode is null &&
        _picker.Access != AgentAccess.None && !string.IsNullOrWhiteSpace(_name.Text);

    private async Task EditAsync(AppAgentBinding binding)
    {
        if (_lifetime is null) return;
        var token = _lifetime.Token;
        var picker = new AgentAccessPicker(_strings, binding.Access);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = binding.Name,
            Content = new ScrollViewer { Content = picker, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            PrimaryButtonText = _strings.Get("ModuleSave"),
            CloseButtonText = _strings.Get("Cancel"),
            IsPrimaryButtonEnabled = false,
        };
        picker.Changed += (_, _) => dialog.IsPrimaryButtonEnabled = picker.Access != binding.Access;
        if (await ContentDialogLifetime.ShowAsync(dialog, token) != ContentDialogResult.Primary) return;
        await _host.SetAccessAsync(binding.Id, picker.Access, token);
    }

    private void OnChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() => { if (_loaded && !_busy) Refresh(); });

    private async Task RunAsync(Func<Task> operation)
    {
        if (_busy) return;
        _busy = true; _create.IsEnabled = _copy.IsEnabled = false; _notice.Text = string.Empty;
        _name.IsEnabled = false;
        _picker.IsHitTestVisible = false;
        try { await operation(); }
        catch (OperationCanceledException) when (!_loaded) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { _notice.Text = _strings.Format("AgentOperationFailed", error.Message); }
        finally
        {
            _busy = false;
            _name.IsEnabled = true;
            _picker.IsHitTestVisible = true;
            if (_loaded) Refresh();
        }
    }

    private void Refresh()
    {
        var bindings = _host.Bindings;
        if (_invitation is { } invitation && (invitation.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
            !bindings.Any(binding => binding.Id == invitation.BindingId && binding.State == AppAgentBindingState.Pending))) _invitation = null;
        _status.Text = _host.ErrorCode is { } code ? _strings.Format("AgentServiceError", code) :
            _host.Endpoint is { } endpoint ? _strings.Format("AgentListening", endpoint.GetLeftPart(UriPartial.Authority)) : _strings.Get("AgentInactive");
        UpdateCreate();
        _copy.IsEnabled = !_busy && _invitation is not null;
        _invitationStatus.Text = _invitation is { } current
            ? _strings.Format("AgentInvitationReady", current.ExpiresAtUtc.ToLocalTime().ToString("t", _strings.Culture)) : string.Empty;
        _invitationStatus.Visibility = string.IsNullOrEmpty(_invitationStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
        _notice.Visibility = string.IsNullOrEmpty(_notice.Text) ? Visibility.Collapsed : Visibility.Visible;
        _bindings.Children.Clear();
        _bindings.Visibility = bindings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _name.Header = _strings.Get(bindings.Count == 0 ? "AgentNameLabel" : "AgentNewName");
        foreach (var binding in bindings)
        {
            var row = new StackPanel { Spacing = 6, Padding = new(0, 8, 0, 8) };
            row.Children.Add(SettingsLayout.Heading(binding.Name));
            var state = _strings.Get(binding.State == AppAgentBindingState.Paired ? "AgentPaired" : "AgentPending");
            var date = binding.LastUsedAtUtc ?? binding.PairedAtUtc ?? binding.CreatedAtUtc;
            row.Children.Add(new TextBlock { Text = state + " · " + _strings.Format("AgentLastActivity", date.ToLocalTime().ToString("g", _strings.Culture)), TextWrapping = TextWrapping.Wrap, Opacity = .7 });
            row.Children.Add(new TextBlock { Text = AgentAccessPicker.Summary(_strings, binding.Access), TextWrapping = TextWrapping.Wrap });
            var edit = new Button { Content = _strings.Get("AgentEditAccess") };
            AutomationProperties.SetName(edit, _strings.Get("AgentEditAccess") + " " + binding.Name);
            AutomationProperties.SetAutomationId(edit, "AgentEditAccess");
            edit.Click += async (_, _) => await RunAsync(() => EditAsync(binding));
            var revoke = new Button { Content = _strings.Get("AgentRevoke"), IsEnabled = !_busy };
            AutomationProperties.SetName(revoke, _strings.Get("AgentRevoke") + " " + binding.Name);
            revoke.Click += async (_, _) => await RunAsync(async () =>
            {
                await _host.RevokeAsync(binding.Id);
                if (_invitation?.BindingId == binding.Id) _invitation = null;
                _notice.Text = _strings.Get("AgentRevoked");
            });
            var actions = new DownloadActionPanel();
            actions.Children.Add(edit);
            actions.Children.Add(revoke);
            row.Children.Add(actions);
            _bindings.Children.Add(SettingsLayout.Card(row));
        }
    }
}
