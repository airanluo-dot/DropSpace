using DropSpace.App.Controls;
using DropSpace.App.Views.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;

namespace DropSpace.App.Views;

public sealed partial class MainPage
{
    public sealed record SettingHit(string Key, string Category, string Label, FrameworkElement? Target, Expander? Details)
    {
        public string Symbol { get; init; } = "magnifyingglass";
        public Visibility ContextVisibility => Target is null ? Visibility.Collapsed : Visibility.Visible;
        public override string ToString() => Target is null ? Label : $"{Label}  ·  {Category}";
    }

    private void ConfigureSettingsSearch(Dictionary<string, StackPanel> groups, Dictionary<string, ScrollViewer> pages)
    {
        SettingsFind.PlaceholderText = _strings.Get("FindSetting");
        AutomationProperties.SetName(SettingsFind, SettingsFind.PlaceholderText);
        SettingsFind.UpdateTextOnSelect = false;
        // Only index declared control labels, never field contents, file paths, device
        // names, account data, module text or clipboard items. No hidden page loads.
        List<SettingHit>? index = null;
        long searchRevision = 0;
        List<SettingHit> BuildIndex()
        {
            var hits = new List<SettingHit>();
            var icons = new Dictionary<string, string> { ["Music"] = "music.note" };
            foreach (var item in _settingsPageOrder)
            {
                var key = (string)item.Tag;
                var category = (string)item.Content;
                icons[key] = ((DropSpaceSymbol)item.Icon).SymbolKey!;
                hits.Add(new(key, category, category, null, null));
                if (key == "General")
                {
                    hits.Add(new(key, category, _strings.Get("StorageLocationTitle.Text"), DataRows, null));
                    hits.Add(new(key, category, _strings.Get("ClearAllButton.Content"), DataRows, null));
                }
                if (key == "Updates")
                    hits.Add(new(key, category, _strings.Get("CheckUpdatesButton.Content"), groups[key], null));
                if (key == "Agents")
                    hits.Add(new(key, category, _strings.Get("AgentEditAccess"), groups[key], null));
                if (key is not ("Agents" or "DLC" or "Relay"))
                    Collect(groups[key], key, category, null);
            }
            var music = _strings.Get("MusicPreferences");
            hits.Add(new("Music", music, music, null, null));
            Collect(_musicPage.Preferences, "Music", music, null);
            return hits.Select(hit => hit with { Symbol = icons[hit.Key] }).ToList();

            void Collect(UIElement node, string key, string category, Expander? details)
            {
                switch (node)
                {
                    case Panel panel:
                        foreach (var child in panel.Children) Collect(child, key, category, details);
                        break;
                    case Border { Child: { } child }: Collect(child, key, category, details); break;
                    case Expander { Content: UIElement body } expander:
                        hits.Add(new(key, category, AutomationProperties.GetName(expander), expander, null));
                        Collect(body, key, category, expander);
                        break;
                    case TextBlock heading when key != "Widgets" && AutomationProperties.GetHeadingLevel(heading) ==
                        Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2:
                        hits.Add(new(key, category, heading.Text, heading, details));
                        break;
                    case SettingsValueSlider or ToggleSwitch or Slider or ComboBox or NumberBox or TextBox or Button:
                        var element = (FrameworkElement)node;
                        if (AutomationProperties.GetAutomationId(element) == "LyricsFontSizeNumber") break;
                        if (key == "Music" && AutomationProperties.GetAutomationId(element) == "TranslationSource")
                        {
                            foreach (var related in new[] { "TranslationBuiltIn", "TranslationLocal", "TranslationCloud",
                                "TranslationAddress", "TranslationApiKey", "TranslationModelId", "TranslationCheck", "TranslationTest",
                                "TranslationAdvanced", "TranslationTimeout", "TranslationRetries", "TranslationConcurrency",
                                "TranslationBatch", "TranslationContext", "TranslationTemperature", "TranslationMaxTokens" })
                                hits.Add(new(key, category, _strings.Get(related), element, details));
                        }
                        var label = AutomationProperties.GetName(element);
                        if (element is ComboBox { Header: string header } && string.IsNullOrEmpty(label)) label = header;
                        if (!string.IsNullOrWhiteSpace(label) && (element is not Button ||
                            AutomationProperties.GetAutomationId(element) == "LyricsFolder" ||
                            AutomationProperties.GetAutomationId(element).StartsWith("Shortcut-", StringComparison.Ordinal)))
                            hits.Add(new(key, category, label, element, details));
                        break;
                    case UserControl { Content: { } content } when node is SettingsForm or DownloadPanel or WidgetEditorView or Music.AiLyricsSettingsCard or Music.LyricsFontSizeControl or Music.LyricsGlowModeControl:
                        Collect(content, key, category, details);
                        break;
                }
            }
        }

        var composition = new SearchComposition(SettingsFind, () => Suggest(SettingsFind));
        SettingsFind.TextChanged += (box, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && !composition.Active) Suggest(box);
        };
        void Suggest(AutoSuggestBox box)
        {
            ++searchRevision;
            var text = box.Text.Trim();
            if (text.Length == 0) { box.ItemsSource = null; return; }
            index ??= BuildIndex();
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var visible = _settingsNavigation!.MenuItems.OfType<NavigationViewItem>()
                .Select(item => (string)item.Tag).ToHashSet(StringComparer.Ordinal);
            var results = index
                .Where(hit => hit.Key == "Music" || visible.Contains(hit.Key))
                .Where(hit => words.All(word => hit.Label.Contains(word, StringComparison.CurrentCultureIgnoreCase) ||
                    hit.Category.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
                .OrderByDescending(hit => hit.Label.StartsWith(text, StringComparison.CurrentCultureIgnoreCase))
                .DistinctBy(hit => (hit.Key, hit.Label)).Take(24).ToArray();
            box.ItemsSource = results.Length == 0
                ? new[] { new SettingHit("", "", _strings.Get("SearchNoMatches"), null, null) }
                : results;
        }
        SettingsFind.QuerySubmitted += async (box, args) =>
        {
            if (composition.Active) return;
            var hit = args.ChosenSuggestion as SettingHit ?? (box.ItemsSource as SettingHit[])?.FirstOrDefault();
            if (hit is null || hit.Key.Length == 0) return;
            var revision = ++searchRevision;
            box.Text = string.Empty;
            box.ItemsSource = null;
            if (hit.Key == "Music")
            {
                var token = _dialogLifetime.Token;
                if (await SelectSectionAsync("Music") is not { } owner || !OwnsNavigation(owner, token)) return;
            }
            else
            {
                var item = _settingsPageOrder.First(i => Equals(i.Tag, hit.Key));
                if (_settingsNavigation is not { } navigation || !navigation.MenuItems.Contains(item)) return;
                navigation.SelectedItem = item;
            }
            if (revision != searchRevision) return;
            var navigationRevision = _viewModel.NavigationRevision;
            var ownerGroup = hit.Details ?? hit.Target as Expander;
            if (ownerGroup is { Visibility: Visibility.Visible }) ownerGroup.IsExpanded = true;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (revision != searchRevision || !_viewModel.IsNavigationCurrent(navigationRevision) ||
                    !IsLoaded || IsModulePageVisible || (hit.Key == "Music" ? !_viewModel.IsMusicVisible :
                    !_viewModel.IsSettingsVisible || _selectedSettingsPage != hit.Key)) return;
                // The old page may still own the measured viewport when SelectionChanged
                // fires. Resolve the destination against the newly arranged scroll content.
                UpdateLayout();
                var scroll = hit.Key == "Music" ? _musicPage.Scroller : pages[hit.Key];
                var target = hit.Target;
                // A dependent option may have been hidden since the index was built.
                // Direct the user to its owner without changing mode on their behalf.
                if (hit.Key == "Music" && hit.Target is not null)
                    target = _musicPage.ResolvePreference(hit.Target);
                if (hit.Key == "Island")
                {
                    if ((hit.Details ?? target) is { Visibility: Visibility.Collapsed }) target = _materialChoice;
                    else if (target == TaskbarCenterToggle && TaskbarCenterRow.Visibility == Visibility.Collapsed ||
                        target == VerticalTaskbarLyricsToggle && VerticalTaskbarLyricsRow.Visibility == Visibility.Collapsed ||
                        target == OverlayPlacementModeCombo && FloatingPlacementControls.Visibility == Visibility.Collapsed)
                        target = IslandTaskbarLeftToggle;
                }
                if (target is { IsLoaded: true, ActualHeight: > 0 })
                    SettingsLayout.Reveal(scroll, target);
                else if (hit.Key == "Music") _musicPage.ShowPreferences();
                else
                {
                    scroll.ChangeView(null, 0, null, true);
                    if (_settingsNavigation?.SelectedItem is NavigationViewItem current) current.Focus(FocusState.Keyboard);
                }
            });
        };
    }

    private async void OnSectionPreferences(object sender, RoutedEventArgs args)
    {
        if (_viewModel.IsMusicVisible) _musicPage.OpenPreferencesMenu(SectionPreferences);
        else await OpenSettingsPageAsync(_viewModel.CurrentSection == "Clipboard" ? "Clipboard" : "Actions");
    }
}
