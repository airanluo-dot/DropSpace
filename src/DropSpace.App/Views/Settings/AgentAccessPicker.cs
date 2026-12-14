using DropSpace.Core.Abstractions;
using DropSpace.Core.Agent;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DropSpace.App.Views.Settings;

internal sealed partial class AgentAccessPicker : StackPanel
{
    private static readonly (AgentAccess Access, string Key)[] Categories =
    [
        (AgentAccess.Space, "PageTitleSpace"), (AgentAccess.Clipboard, "AgentClipboard"),
        (AgentAccess.Recent, "AgentRecent"), (AgentAccess.Music, "AgentMusic"),
        (AgentAccess.Downloads, "AgentDownloads"), (AgentAccess.Sharing, "AgentSharing"),
        (AgentAccess.Extensions, "AgentExtensions"), (AgentAccess.System, "AgentSystem"),
        (AgentAccess.Preferences, "AgentPreferences"),
    ];
    private readonly Grid _grid = new() { ColumnSpacing = 10, RowSpacing = 2 };
    private readonly CheckBox _all;
    private readonly CheckBox _control;
    private bool _setting;

    public AgentAccess Access { get; private set; }
    public event EventHandler? Changed;

    public AgentAccessPicker(IAppStringLocalizer strings, AgentAccess initial)
    {
        Spacing = 6;
        var top = new Grid();
        top.ColumnDefinitions.Add(new());
        top.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = SettingsLayout.Heading(strings.Get("AgentReadable"));
        title.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(title);
        _all = Choice("AgentAllData", "AgentAllData");
        Grid.SetColumn(_all, 1);
        top.Children.Add(_all);
        Children.Add(top);
        Children.Add(new TextBlock { Text = strings.Get("AgentAccessDescription"), TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["DropSpaceSecondaryTextStyle"] });
        foreach (var (access, key) in Categories)
        {
            var box = Choice(key, "AgentAccess" + access);
            box.Tag = access;
            box.RegisterPropertyChangedCallback(CheckBox.IsCheckedProperty, (_, _) => Sync());
            _grid.Children.Add(box);
        }
        SetColumns(2);
        _grid.SizeChanged += (_, e) => SetColumns(e.NewSize.Width >= 512 ? 3 : e.NewSize.Width >= 320 ? 2 : 1);
        Children.Add(_grid);
        _control = Choice("AgentFull", "AgentFull");
        _control.RegisterPropertyChangedCallback(CheckBox.IsCheckedProperty, (_, _) => Sync());
        Children.Add(_control);
        var help = strings.Get("AgentFullHelp");
        AutomationProperties.SetHelpText(_control, help);
        Children.Add(new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Style = (Style)Application.Current.Resources["DropSpaceSecondaryTextStyle"] });
        _all.RegisterPropertyChangedCallback(CheckBox.IsCheckedProperty, (_, _) =>
        {
            if (!_setting) Set(Access.HasFlag(AgentAccess.AllData) ? AgentAccess.None : AgentAccess.AllData);
        });
        Set(initial);

        CheckBox Choice(string key, string id)
        {
            var label = strings.Get(key);
            var choice = new CheckBox { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(choice, label);
            AutomationProperties.SetAutomationId(choice, id);
            return choice;
        }
    }

    public static string Summary(IAppStringLocalizer strings, AgentAccess access) => access switch
    {
        AgentAccess.None => strings.Get("AgentNoAccess"),
        AgentAccess.Full => strings.Get("AgentFull"),
        _ => strings.Format("AgentReadOnly", string.Join(" · ", Categories.Where(c => access.HasFlag(c.Access))
            .Select(c => strings.Get(c.Key)))),
    };

    public void Set(AgentAccess access)
    {
        _setting = true;
        foreach (var box in _grid.Children.OfType<CheckBox>()) box.IsChecked = access.HasFlag((AgentAccess)box.Tag);
        _control.IsChecked = access == AgentAccess.Full;
        _setting = false;
        Sync();
    }

    private void Sync()
    {
        if (_setting) return;
        _setting = true;
        var access = AgentAccess.None;
        foreach (var box in _grid.Children.OfType<CheckBox>())
            if (box.IsChecked == true) access |= (AgentAccess)box.Tag;
        _all.IsChecked = access == AgentAccess.None ? false : access == AgentAccess.AllData ? true : null;
        _control.IsEnabled = access == AgentAccess.AllData;
        if (!_control.IsEnabled) _control.IsChecked = false;
        Access = _control.IsChecked == true ? AgentAccess.Full : access;
        _setting = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void SetColumns(int count)
    {
        if (_grid.ColumnDefinitions.Count == count) return;
        _grid.ColumnDefinitions.Clear();
        _grid.RowDefinitions.Clear();
        for (var i = 0; i < count; i++) _grid.ColumnDefinitions.Add(new());
        for (var i = 0; i < _grid.Children.Count; i++)
        {
            if (i % count == 0) _grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var box = (CheckBox)_grid.Children[i];
            Grid.SetRow(box, i / count);
            Grid.SetColumn(box, i % count);
        }
    }
}
