using DropSpace.App.Views.Settings;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using DropSpace.Infrastructure.Lyrics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Views.Music;

// The editor owns one draft. Network operations are scoped to the current
// address and are retired on any change, cancellation, or dialog dismissal.
internal sealed class TranslationProfileEditor
{
    private readonly IAppStringLocalizer _strings;
    private readonly ChatTranslationClient _client;
    private readonly LyricsTranslationSource _source;
    private readonly string _target;
    private readonly Guid _draftId = Guid.NewGuid();
    private readonly IReadOnlyList<TranslationPreset> _presets;
    private readonly ContentDialog _dialog = new() { DefaultButton = ContentDialogButton.None };
    private readonly ComboBox _preset = new();
    private readonly TextBox _name = new() { MaxLength = 80 };
    private readonly TextBox _address = new() { MaxLength = 1024, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
    private readonly PasswordBox _password = new() { MaxLength = 2560, PasswordRevealMode = PasswordRevealMode.Hidden };
    private readonly CheckBox _reveal = new() { MinWidth = 0 };
    private readonly ComboBox _model = new() { IsEditable = true };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly Button _list;
    private readonly Button _test;
    private readonly Button _forget;
    private readonly NumberBox _timeout = Number(3, 300);
    private readonly NumberBox _retries = Number(0, 2);
    private readonly NumberBox _parallel = Number(1, 3);
    private readonly NumberBox _batch = Number(1, 12);
    private readonly NumberBox _context = Number(0, 3);
    private readonly NumberBox _temperature = Number(0, 2, .1);
    private readonly NumberBox _tokens = Number(32, 8192, 64);
    private CancellationTokenSource? _request;
    private CancellationToken _lifetime;
    private bool _changing;
    private bool _listed;
    private string? _clearedHint;
    private string _lastDefaultName = string.Empty;
    private TranslationAccess? _accepted;

    internal TranslationProfileEditor(IAppStringLocalizer strings, ChatTranslationClient client,
        LyricsTranslationSource source, string target, TranslationAccess? existing)
    {
        _strings = strings;
        _client = client;
        _source = source;
        _target = target;
        var cloud = source == LyricsTranslationSource.CloudApi;
        _presets = cloud ? TranslationPreset.Cloud : TranslationPreset.Local;
        var profile = existing?.Connection;
        _dialog.Title = strings.Get(profile is null ? "TranslationAdd" : "TranslationEdit");
        _dialog.PrimaryButtonText = strings.Get("TranslationUse");
        _dialog.CloseButtonText = strings.Get("Cancel");
        _dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                _accepted = Draft(requireModel: true);
                CancelRequest();
            }
            catch (TranslationServiceException error)
            {
                args.Cancel = true;
                Status(strings.Get(TranslationError.Key(error.Failure)));
                _status.StartBringIntoView();
            }
        };
        // WinUI draws keyboard focus outside the control. Keep its outline
        // inside the scroll presenter even when a row fills the dialog width.
        var body = new StackPanel { Spacing = 10, Padding = new Thickness(4) };
        body.Children.Add(new TextBlock
        {
            Text = strings.Get(cloud ? "TranslationCloudWarning" : "TranslationLocalWarning"),
            TextWrapping = TextWrapping.Wrap,
        });
        foreach (var item in _presets) _preset.Items.Add(item.Name);
        _preset.Items.Add(strings.Get("TranslationCustom"));
        var index = profile is null ? 0 : _presets.ToList().FindIndex(p => p.Id == profile.Preset);
        _preset.SelectedIndex = index >= 0 ? index : _presets.Count;
        _lastDefaultName = index >= 0 ? _presets[index].Name : string.Empty;
        _name.Text = profile?.Name ?? _lastDefaultName;
        _address.Text = profile?.BaseUrl ?? _presets[0].BaseUrl;
        _model.Text = profile?.Model ?? string.Empty;
        _model.PlaceholderText = strings.Get("TranslationModelHint");
        if (existing is not null) _password.Password = existing.RevealKey(existing.Connection);
        _preset.SelectionChanged += OnPresetChanged;
        var observedAddress = _address.Text;
        // Retire the old credential synchronously. A queued TextChanged
        // notification could otherwise be overtaken by Submit or Test.
        _address.TextChanging += (_, _) =>
        {
            if (!_changing && observedAddress != _address.Text) RetireAddress();
            observedAddress = _address.Text;
        };
        _reveal.Content = strings.Get("TranslationShowKey");
        _reveal.Checked += (_, _) => _password.PasswordRevealMode = PasswordRevealMode.Visible;
        _reveal.Unchecked += (_, _) => _password.PasswordRevealMode = PasswordRevealMode.Hidden;
        _forget = ActionButton("TranslationRemoveKey", (_, _) =>
        {
            ClearCredential("TranslationRemoveKeyHint");
        });
        _forget.IsEnabled = existing?.HasKey == true;
        _list = ActionButton("TranslationCheck", async (_, _) => await ProbeAsync(false));
        _test = ActionButton("TranslationTest", async (_, _) => await ProbeAsync(true));
        _password.PasswordChanged += (_, _) =>
        {
            _forget.IsEnabled = _password.Password.Length != 0;
            if (_forget.IsEnabled) _clearedHint = null;
            InvalidateModels();
            if (_clearedHint is not null) Status(strings.Get(_clearedHint));
        };
        _model.DropDownOpened += async (_, _) =>
        {
            if (!_listed && _request is null) await ProbeAsync(false);
        };
        _model.TextSubmitted += (_, args) => { args.Handled = true; _model.Text = args.Text; };
        _model.SelectionChanged += (_, _) =>
        {
            if (_changing) return;
            if (_model.SelectedItem is string id) _model.Text = id;
            CancelRequest();
        };
        _name.Header = strings.Get("TranslationProfileName");
        _address.Header = strings.Get("TranslationAddress");
        _password.Header = strings.Get(cloud ? "TranslationApiKey" : "TranslationOptionalKey");
        _model.Header = strings.Get("TranslationModelId");
        _model.HorizontalAlignment = HorizontalAlignment.Stretch;
        Identify(_name, "TranslationProfileName");
        Identify(_address, "TranslationAddress");
        Identify(_password, cloud ? "TranslationApiKey" : "TranslationOptionalKey");
        Identify(_model, "TranslationModelId");
        body.Children.Add(Row("TranslationService", _preset));
        body.Children.Add(_name);
        body.Children.Add(_address);
        body.Children.Add(_password);
        var keyActions = new DownloadActionPanel();
        keyActions.Children.Add(_reveal);
        keyActions.Children.Add(_forget);
        body.Children.Add(keyActions);
        body.Children.Add(_model);
        var actions = new DownloadActionPanel();
        actions.Children.Add(_list);
        actions.Children.Add(_test);
        body.Children.Add(actions);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        body.Children.Add(_status);
        _timeout.Value = profile?.TimeoutSeconds ?? 45;
        _retries.Value = profile?.Retries ?? 0;
        _parallel.Value = profile?.Concurrency ?? 1;
        _batch.Value = profile?.BatchSize ?? (cloud ? 4 : 1);
        _context.Value = profile?.ContextLines ?? (cloud ? 1 : 0);
        _temperature.Value = profile?.Temperature ?? double.NaN;
        _tokens.Value = profile?.MaxOutputTokens ?? double.NaN;
        _temperature.PlaceholderText = _tokens.PlaceholderText = strings.Get("TranslationDefault");
        var advanced = new StackPanel();
        advanced.Children.Add(Row("TranslationTimeout", _timeout));
        advanced.Children.Add(Row("TranslationRetries", _retries));
        advanced.Children.Add(Row("TranslationConcurrency", _parallel));
        advanced.Children.Add(Row("TranslationBatch", _batch));
        advanced.Children.Add(Row("TranslationContext", _context));
        advanced.Children.Add(Row("TranslationTemperature", _temperature));
        advanced.Children.Add(Row("TranslationMaxTokens", _tokens));
        advanced.Children.Add(new TextBlock { Text = strings.Get("TranslationRetryHint"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(SettingsLayout.Details(strings.Get("TranslationAdvanced"), advanced));
        _dialog.Content = new ScrollViewer
        {
            Content = body, VerticalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 8, 0),
        };
    }

    internal async Task<TranslationAccess?> ShowAsync(XamlRoot root, CancellationToken token)
    {
        _dialog.XamlRoot = root;
        _lifetime = token;
        try
        {
            return await ContentDialogLifetime.ShowAsync(_dialog, token) == ContentDialogResult.Primary ? _accepted : null;
        }
        finally
        {
            CancelRequest();
            _reveal.IsChecked = false;
            _password.Password = string.Empty;
            if (_accepted is null) _client.ForgetUsage(_draftId);
            _accepted = null;
        }
    }

    private void Identify(FrameworkElement control, string key)
    {
        AutomationProperties.SetAutomationId(control, key);
        AutomationProperties.SetName(control, _strings.Get(key));
    }

    private Button ActionButton(string key, RoutedEventHandler handler)
    {
        var button = DownloadActionPanel.Create(_strings.Get(key));
        Identify(button, key);
        button.Click += handler;
        return button;
    }

    private static NumberBox Number(double min, double max, double step = 1) => new()
    {
        Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 5,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 100,
    };

    private Grid Row(string key, Control control)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new());
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(new TextBlock { Text = _strings.Get(key), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(control, 1);
        Identify(control, key);
        row.Children.Add(control);
        return SettingsLayout.Row(row);
    }

    private void OnPresetChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_changing || _preset.SelectedIndex < 0) return;
        _changing = true;
        try
        {
            var selected = _presets.ElementAtOrDefault(_preset.SelectedIndex);
            if (_name.Text.Length == 0 || _name.Text == _lastDefaultName) _name.Text = selected?.Name ?? string.Empty;
            _lastDefaultName = selected?.Name ?? string.Empty;
            _address.Text = selected?.BaseUrl ?? string.Empty;
            _model.Text = string.Empty;
            RetireAddress();
        }
        finally { _changing = false; }
    }

    private void RetireAddress()
    {
        if (_password.Password.Length > 0) ClearCredential("TranslationKeyCleared");
        else
        {
            _reveal.IsChecked = false;
            InvalidateModels();
        }
    }

    private void ClearCredential(string hint)
    {
        _reveal.IsChecked = false;
        _clearedHint = hint;
        _password.Password = string.Empty;
        _forget.IsEnabled = false;
        InvalidateModels();
        Status(_strings.Get(hint));
    }

    private void InvalidateModels()
    {
        CancelRequest();
        _listed = false;
        var old = _model.Text;
        _model.Items.Clear();
        _model.Text = old;
        Status(string.Empty);
    }

    private void CancelRequest()
    {
        var current = _request;
        _request = null;
        current?.Cancel();
        _list.IsEnabled = _test.IsEnabled = true;
    }

    private TranslationAccess Draft(bool requireModel)
    {
        var rawName = _name.Text.Trim();
        var address = TranslationConnection.CanonicalAddress(_source, _address.Text.Trim());
        var preset = _presets.ElementAtOrDefault(_preset.SelectedIndex)?.Id ?? "custom";
        var entry = new TranslationConnection(_draftId, _source,
            rawName.Length > 0 ? rawName : new Uri(address).IdnHost, preset, address, _model.Text.Trim())
        {
            TimeoutSeconds = Whole(_timeout), Retries = Whole(_retries), Concurrency = Whole(_parallel),
            BatchSize = Whole(_batch), ContextLines = Whole(_context),
            Temperature = double.IsNaN(_temperature.Value) ? null : _temperature.Value,
            MaxOutputTokens = double.IsNaN(_tokens.Value) ? null : Whole(_tokens),
        }.Validate(requireModel);
        return new(entry, _password.Password);

        static int Whole(NumberBox box) => double.IsFinite(box.Value) && box.Value == Math.Truncate(box.Value)
            ? (int)box.Value : throw new TranslationServiceException(TranslationFailure.InvalidOptions);
    }

    private async Task ProbeAsync(bool translate)
    {
        CancelRequest();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _request = request;
        bool Current() => !request.IsCancellationRequested && ReferenceEquals(request, _request);
        _test.IsEnabled = _list.IsEnabled = false;
        Status(_strings.Get("TranslationConnecting"));
        try
        {
            var access = Draft(translate);
            if (translate)
            {
                var text = await _client.TestTranslationAsync(access, _target, request.Token);
                if (Current() && _model.Text.Trim() == access.Connection.Model)
                    Status(_strings.Format("TranslationTrialResult", text));
                return;
            }
            var models = await _client.ListModelsAsync(access, request.Token);
            if (!Current()) return;
            var typed = _model.Text;
            _changing = true;
            try
            {
                _model.Items.Clear();
                foreach (var id in models) _model.Items.Add(id);
                _model.Text = typed;
                _listed = true;
            }
            finally { _changing = false; }
            Status(_strings.Format("TranslationConnected", models.Count));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (TranslationServiceException error)
        {
            if (Current()) Status(_strings.Get(TranslationError.Key(error.Failure)));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Current()) Status(_strings.Get("TranslationUnreachable"));
        }
        finally
        {
            if (ReferenceEquals(_request, request)) CancelRequest();
        }
    }

    private void Status(string value)
    {
        _status.Text = value;
        _status.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
    }
}

internal static class TranslationError
{
    internal static string Key(TranslationFailure failure) => failure switch
    {
        TranslationFailure.NotConfigured => "TranslationNotConfigured",
        TranslationFailure.InvalidAddress => "TranslationInvalidAddress",
        TranslationFailure.InvalidOptions => "TranslationInvalidOptions",
        TranslationFailure.MissingKey => "TranslationMissingKey",
        TranslationFailure.Storage => "TranslationStorageError",
        TranslationFailure.AccessDenied => "TranslationAccessDenied",
        TranslationFailure.ModelUnavailable => "TranslationModelUnavailable",
        TranslationFailure.RateLimited => "TranslationRateLimited",
        TranslationFailure.InsufficientBalance => "TranslationInsufficientBalance",
        TranslationFailure.Timeout => "TranslationTimedOut",
        TranslationFailure.Redirect => "TranslationRedirect",
        TranslationFailure.InvalidResponse => "TranslationInvalidResponse",
        TranslationFailure.RequestRejected => "TranslationRequestRejected",
        TranslationFailure.ServiceUnavailable => "TranslationUnavailable",
        _ => "TranslationUnreachable",
    };
}
