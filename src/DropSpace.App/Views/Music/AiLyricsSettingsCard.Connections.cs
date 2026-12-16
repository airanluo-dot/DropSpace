using DropSpace.App.Services.Media;
using DropSpace.App.Views.Settings;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using DropSpace.Infrastructure.Lyrics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Views.Music;

public sealed partial class AiLyricsSettingsCard
{
    private readonly ComboBox _source = new();
    private readonly ComboBox _profiles = new();
    private Grid _profileRow = null!;
    private readonly StackPanel _builtIn = new() { Spacing = 8 };
    private readonly StackPanel _connected = new() { Spacing = 8 };
    private readonly TextBlock _profileDetails = new() { TextWrapping = TextWrapping.Wrap, Opacity = .75 };
    private readonly TextBlock _serviceStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _usage = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .75 };
    private Button _profileAdd = null!, _profileEdit = null!, _profileDelete = null!;
    private LyricsTranslationSource _shownSource;
    private bool _loadingProfiles;
    private long _listRevision;
    private bool IsBuiltIn => _editor.Settings.Lyrics.TranslationSource == LyricsTranslationSource.BuiltIn;
    internal ComboBox SourceSelector => _source;
    internal FrameworkElement ProfileControl => _profileRow.Visibility == Visibility.Visible ? _profiles : _profileAdd;

    private void CreateConnectionControls(StackPanel body)
    {
        Grid Choice(StackPanel parent, ComboBox control, string key)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = _strings.Get(key), VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(control, 1);
            AutomationProperties.SetName(control, _strings.Get(key));
            AutomationProperties.SetAutomationId(control, key);
            row.Children.Add(control);
            parent.Children.Add(SettingsLayout.Row(row));
            return row;
        }
        Button Action(string key, RoutedEventHandler handler)
        {
            var button = DownloadActionPanel.Create(_strings.Get(key));
            AutomationProperties.SetName(button, _strings.Get(key));
            AutomationProperties.SetAutomationId(button, key);
            button.Click += handler;
            return button;
        }

        foreach (var key in new[] { "TranslationBuiltIn", "TranslationLocal", "TranslationCloud" })
            _source.Items.Add(_strings.Get(key));
        _source.SelectionChanged += OnSourceSelected;
        Choice(body, _source, "TranslationSource");
        _profiles.PlaceholderText = _strings.Get("TranslationChoose");
        _profiles.SelectionChanged += OnProfileSelected;
        _profileRow = Choice(_connected, _profiles, "TranslationProfile");
        _connected.Children.Add(_profileDetails);
        var actions = new DownloadActionPanel();
        _profileAdd = Action("TranslationAdd", (_, _) => StartOperation((generation, token) => EditProfileAsync(false, generation, token)));
        _profileEdit = Action("TranslationEdit", (_, _) => StartOperation((generation, token) => EditProfileAsync(true, generation, token)));
        _profileDelete = Action("TranslationDelete", (_, _) => StartOperation(DeleteProfileAsync));
        actions.Children.Add(_profileAdd);
        actions.Children.Add(_profileEdit);
        actions.Children.Add(_profileDelete);
        _connected.Children.Add(actions);
        AutomationProperties.SetLiveSetting(_serviceStatus, AutomationLiveSetting.Polite);
        _connected.Children.Add(_serviceStatus);
        _connected.Children.Add(_usage);
        body.Children.Add(_connected);
        body.Children.Add(_builtIn);
    }

    private static LyricsSettings WithProfile(LyricsSettings settings, LyricsTranslationSource source, Guid id) => source switch
    {
        LyricsTranslationSource.LocalService => settings with { LocalTranslationProfile = id },
        LyricsTranslationSource.CloudApi => settings with { CloudTranslationProfile = id },
        _ => throw new InvalidOperationException(),
    };

    private async Task<bool> ConfirmSourceAsync(LyricsTranslationSource source, string? name, CancellationToken token)
    {
        if (source == LyricsTranslationSource.BuiltIn) return true;
        var cloud = source == LyricsTranslationSource.CloudApi;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _strings.Get(cloud ? "TranslationCloud" : "TranslationLocal"),
            Content = new TextBlock
            {
                Text = (string.IsNullOrWhiteSpace(name) ? string.Empty : name + "\n\n") +
                    _strings.Get(cloud ? "TranslationCloudWarning" : "TranslationLocalWarning"),
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = _strings.Get("TranslationContinue"),
            CloseButtonText = _strings.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await ContentDialogLifetime.ShowAsync(dialog, token) == ContentDialogResult.Primary;
    }

    private void OnSourceSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_syncing || _source.SelectedIndex < 0) return;
        var selected = (LyricsTranslationSource)_source.SelectedIndex;
        if (selected == _editor.Settings.Lyrics.TranslationSource) return;
        StartOperation(async (generation, token) =>
        {
            var target = _editor.Settings.Lyrics with { TranslationSource = selected };
            string? destination = null;
            if (target.ActiveTranslationProfile != Guid.Empty)
            {
                // The confirmation only needs a destination. A missing or damaged
                // profile must not lock users out of creating a replacement.
                var profiles = await _service.Profiles.ListAsync(selected, token);
                var connection = profiles.FirstOrDefault(p => p.Connection.Id == target.ActiveTranslationProfile)?.Connection;
                if (connection is not null) destination = connection.Name + "\n" + connection.BaseUrl;
            }
            if (!await ConfirmSourceAsync(selected, destination, token)) return;
            if (await SaveAsync(generation, value => value with { Lyrics = value.Lyrics with { TranslationSource = selected } })
                && selected == LyricsTranslationSource.BuiltIn && IsCurrent(generation)) _ = _dlc.RefreshAsync();
        }, independentOfDownloads: true);
    }

    private void OnProfileSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_syncing || _loadingProfiles || _profiles.SelectedItem is not ComboBoxItem { Tag: TranslationProfileSummary profile })
            return;
        var requested = profile.Connection;
        var current = _editor.Settings.Lyrics;
        if (current.TranslationSource != requested.Source || current.ActiveTranslationProfile == requested.Id) return;
        StartOperation(async (generation, token) =>
        {
            if (current.AiTranslationEnabled && !await ConfirmSourceAsync(requested.Source,
                requested.Name + "\n" + requested.BaseUrl, token)) return;
            await SaveAsync(generation, value => value.Lyrics.TranslationSource == requested.Source
                ? value with { Lyrics = WithProfile(value.Lyrics, requested.Source, requested.Id) } : value);
        });
    }

    private async Task EditProfileAsync(bool edit, int generation, CancellationToken token)
    {
        var settings = _editor.Settings;
        var source = settings.Lyrics.TranslationSource;
        if (source == LyricsTranslationSource.BuiltIn) return;
        var oldId = settings.Lyrics.ActiveTranslationProfile;
        var existing = edit ? await _service.Profiles.OpenAsync(oldId, source, token) : null;
        var dialog = new TranslationProfileEditor(_strings, _service.Connections, source,
            LyricsTranslationTargetPolicy.ToLanguageTag(settings.LyricsTranslationTarget), existing);
        var entry = await dialog.ShowAsync(XamlRoot, token);
        if (entry is null) return;
        var draft = entry.Connection.Id;
        if (!IsCurrent(generation))
        {
            _service.Connections.ForgetUsage(draft);
            return;
        }
        if (existing is not null)
        {
            entry = entry.AsEditOf(existing);
            if (ReferenceEquals(entry, existing))
            {
                _service.Connections.CombineUsage(draft, oldId);
                return;
            }
        }
        try { await _service.Profiles.SaveAsync(entry, token); }
        catch { _service.Connections.ForgetUsage(draft); throw; }
        var id = entry.Connection.Id;
        try
        {
            if (!await SaveAsync(generation, value =>
                value.Lyrics.TranslationSource == source && value.Lyrics.ActiveTranslationProfile == oldId
                ? value with { Lyrics = WithProfile(value.Lyrics, source, id) } : value)) return;
        }
        finally
        {
            // An unload can race the settings commit. Inspect the committed
            // reference before removing either encrypted snapshot.
            var active = _editor.Settings.Lyrics with { TranslationSource = source };
            if (active.ActiveTranslationProfile != id)
            {
                await _service.Profiles.DeleteAsync(id, CancellationToken.None);
                _service.Connections.ForgetUsage(id);
            }
            else if (existing is not null)
            {
                await _service.Profiles.DeleteAsync(oldId, CancellationToken.None);
                if (entry.Connection.CachePartition != Guid.Empty) _service.Connections.CombineUsage(oldId, id);
                else _service.Connections.ForgetUsage(oldId);
            }
            if (IsCurrent(generation)) BeginLoadProfiles(source);
        }
    }

    private async Task DeleteProfileAsync(int generation, CancellationToken token)
    {
        var settings = _editor.Settings.Lyrics;
        var source = settings.TranslationSource;
        var id = settings.ActiveTranslationProfile;
        if (id == Guid.Empty) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = _strings.Get("TranslationDelete"),
            Content = _strings.Get("TranslationDeleteConfirm"),
            PrimaryButtonText = _strings.Get("RemoveConfirmButton"), CloseButtonText = _strings.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await ContentDialogLifetime.ShowAsync(dialog, token) != ContentDialogResult.Primary) return;
        if (!await SaveAsync(generation, value => value.Lyrics.TranslationSource == source &&
            value.Lyrics.ActiveTranslationProfile == id ? value with { Lyrics = WithProfile(value.Lyrics, source, Guid.Empty) } : value))
            return;
        var active = _editor.Settings.Lyrics with { TranslationSource = source };
        if (active.ActiveTranslationProfile != Guid.Empty) return;
        await _service.Profiles.DeleteAsync(id, CancellationToken.None);
        _service.Connections.ForgetUsage(id);
        if (IsCurrent(generation)) BeginLoadProfiles(source);
    }

    private void BeginLoadProfiles(LyricsTranslationSource source)
    {
        var revision = ++_listRevision;
        _loadingProfiles = true;
        if (_shownSource != source)
        {
            _profiles.Items.Clear();
            _profileDetails.Text = string.Empty;
        }
        _shownSource = source;
        if (_lifetime is not null && source != LyricsTranslationSource.BuiltIn)
            _ = LoadProfilesAsync(source, revision, _lifetime.Token);
        else _loadingProfiles = false;
    }

    private async Task LoadProfilesAsync(LyricsTranslationSource source, long revision, CancellationToken token)
    {
        bool Current() => !token.IsCancellationRequested && _listRevision == revision && _editor.Settings.Lyrics.TranslationSource == source;
        try
        {
            var entries = await _service.Profiles.ListAsync(source, token);
            if (!Current()) return;
            // Replace the items on one dispatcher turn. A same-source update
            // should not collapse the row while reading protected metadata.
            _profiles.Items.Clear();
            foreach (var entry in entries)
            {
                var item = new ComboBoxItem { Content = entry.Connection.Name, Tag = entry };
                ToolTipService.SetToolTip(item, entry.Connection.BaseUrl + "\n" + entry.Connection.Model);
                _profiles.Items.Add(item);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (Current()) _errorMessage = _strings.Get("TranslationStorageError");
        }
        finally
        {
            if (Current()) { _loadingProfiles = false; Refresh(); }
        }
    }

    private void OnUsage(object? sender, EventArgs args)
    {
        var generation = _generation;
        DispatcherQueue.TryEnqueue(() => { if (IsCurrent(generation)) ShowUsage(_editor.Settings.Lyrics.ActiveTranslationProfile); });
    }

    private void ShowUsage(Guid id)
    {
        var usage = _service.Connections.Usage(id);
        _usage.Text = usage is { } count ? _strings.Format("TranslationUsage", count.InputTokens, count.OutputTokens, count.TotalTokens) : string.Empty;
        _usage.Visibility = usage.HasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshSource(LyricsSettings settings)
    {
        var source = settings.TranslationSource;
        _source.SelectedIndex = (int)source;
        _source.IsEnabled = !_busy;
        _builtIn.Visibility = IsBuiltIn ? Visibility.Visible : Visibility.Collapsed;
        _connected.Visibility = IsBuiltIn ? Visibility.Collapsed : Visibility.Visible;
        if (_shownSource != source) BeginLoadProfiles(source);
        if (IsBuiltIn) return;
        var id = settings.ActiveTranslationProfile;
        var item = _profiles.Items.OfType<ComboBoxItem>().FirstOrDefault(x =>
            x.Tag is TranslationProfileSummary entry && entry.Connection.Id == id);
        if (!_loadingProfiles) _profiles.SelectedItem = item;
        var hasChoices = _profiles.Items.Count > 0;
        var hasSelection = id != Guid.Empty && !_loadingProfiles;
        // Before the first save there is nothing to choose, edit or remove.
        // A damaged active profile still needs an accessible removal action.
        _profileRow.Visibility = hasChoices ? Visibility.Visible : Visibility.Collapsed;
        _profiles.IsEnabled = !_busy && !_loadingProfiles && hasChoices;
        _profileAdd.IsEnabled = !_busy;
        _profileEdit.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        _profileDelete.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        _profileEdit.IsEnabled = !_busy && item is not null;
        _profileDelete.IsEnabled = !_busy && hasSelection;
        _profileDetails.Text = item?.Tag is TranslationProfileSummary selected
            ? selected.Connection.Model + " · " + selected.Connection.BaseUrl :
            hasSelection && !_busy ? _strings.Get("TranslationStorageError") : string.Empty;
        _profileDetails.Visibility = _profileDetails.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var error = source == LyricsTranslationSource.CloudApi && item?.Tag is TranslationProfileSummary { HasKey: false }
            ? TranslationFailure.MissingKey : _service.ServiceFailure;
        _serviceStatus.Text = error != TranslationFailure.None ? _strings.Get(TranslationError.Key(error)) :
            settings.AiTranslationEnabled ? _service.TranslationState switch
            {
                AiLyricsTranslationState.Translating => _strings.Get("AiLyricsTranslating"),
                AiLyricsTranslationState.Completed => _strings.Get("AiLyricsTranslationComplete"),
                AiLyricsTranslationState.Unavailable => _strings.Get("TranslationUnavailable"),
                _ => string.Empty,
            } : string.Empty;
        _serviceStatus.Visibility = _serviceStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowUsage(id);
    }
}
