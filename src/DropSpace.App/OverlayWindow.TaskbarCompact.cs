using DropSpace.App.ViewModels;
using DropSpace.App.Views.Island;
using DropSpace.Core.Island;
using DropSpace.Core.Overlay;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace DropSpace.App;

public sealed partial class OverlayWindow
{
    private readonly Dictionary<TextBlock, long> _compactTextSubscriptions = [];

    private void OnCompactContentLoaded(object sender, RoutedEventArgs args)
    {
        foreach (var label in new[] { FileCompactTitle, ActivityTitle, ActivityDetail })
            _compactTextSubscriptions[label] = label.RegisterPropertyChangedCallback(TextBlock.TextProperty, OnCompactTextChanged);
    }

    private void OnCompactContentUnloaded(object sender, RoutedEventArgs args)
    {
        foreach (var (label, token) in _compactTextSubscriptions)
            label.UnregisterPropertyChangedCallback(TextBlock.TextProperty, token);
        _compactTextSubscriptions.Clear();
    }

    private void OnCompactTextChanged(DependencyObject sender, DependencyProperty property)
    {
        // Bindings can update after the coordinator presented the activity or file.
        // Coalesce their measurements with the existing media geometry refresh.
        if ((_taskbarAnchor.HasValue || FloatingVertical) && _isVisible && CompactPanel.Visibility == Visibility.Visible)
            OnMediaGeometryChanged(sender, EventArgs.Empty);
    }

    // Reuse the presentation heartbeat. A hidden clock has no timer or pending work.
    internal void RefreshVisibleIdleClock()
    {
        if (_isVisible && !_closing && _presentedState == OverlayState.Compact &&
            IdleClock.Visibility == Visibility.Visible && UpdateIdleClock())
            OnMediaGeometryChanged(this, EventArgs.Empty);
    }

    private bool UpdateIdleClock()
    {
        var time = DateTime.Now.ToString("t", System.Globalization.CultureInfo.CurrentCulture);
        if (time == IdleClock.Text) return false;
        IdleClock.Text = time;
        return true;
    }

    private bool FloatingVertical => !_mediaViewModel.Settings.IslandAppearance.TaskbarLeft &&
        _mediaViewModel.Settings.IslandAppearance.FloatingVertical;
    private bool VerticalCompact => FloatingVertical || _taskbarAnchor is { Vertical: true };

    private void PrepareCompactMediaLayout()
    {
        var pixelsPerContentDip = _monitor.Scale * _mediaViewModel.Settings.IslandAppearance.CompactScale;
        var docked = _taskbarAnchor.HasValue;
        var bounded = docked || FloatingVertical;
        var width = AvailableCompactWidthPixels / pixelsPerContentDip;
        var height = bounded ? AvailableCompactHeightPixels / pixelsPerContentDip : 0;
        MusicCompact.SetTaskbarLayout(height, docked && !VerticalCompact ? DockedPadding(width, height) : 0,
            VerticalCompact, FloatingVertical, _taskbarAnchor is { ReverseAlong: true });
        MusicCompact.SetAvailableWidth(width - (bounded ? 0 : 36));
    }

    private void ApplyCompactContentLayout(IslandPresentationVariant variant, bool hasModuleText, bool mediaCompact)
    {
        var docked = _taskbarAnchor.HasValue;
        var scale = _mediaViewModel.Settings.IslandAppearance.CompactScale;
        var pixelsPerContentDip = _monitor.Scale * scale;
        var slotWidth = AvailableCompactWidthPixels / pixelsPerContentDip;
        if (FloatingVertical) slotWidth = Math.Min(slotWidth, mediaCompact ? MusicCompact.FloatingMusicThickness : IslandGeometry.EmptyCompact.Height);
        var slotHeight = AvailableCompactHeightPixels / pixelsPerContentDip;
        var vertical = VerticalCompact;
        var bounded = docked || vertical;
        var padding = vertical ? CompactMusicMetrics.SideInset(slotWidth) : docked ? DockedPadding(slotWidth, slotHeight) : mediaCompact ? CompactMusicMetrics.FloatingEndPadding : 18d;
        var activity = (SystemActivityViewModel)ActivityCompact.DataContext;
        ArrangeCompactAccessories(docked, slotWidth, slotHeight, hasModuleText, activity.IsVolume);

        IslandGeometry geometry;
        HorizontalDetails.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        SideDetails.Visibility = vertical && !mediaCompact ? Visibility.Visible : Visibility.Collapsed;
        if (vertical)
        {
            var contentHeight = mediaCompact ? MusicCompact.IdealIslandHeight :
                ArrangeSideDetails(variant, slotWidth, slotHeight, padding, activity, hasModuleText);
            var minimumHeight = FloatingVertical && !mediaCompact ? slotWidth * IslandGeometry.EmptyCompactAspectRatio : slotWidth;
            var height = Math.Min(slotHeight, Math.Max(minimumHeight, contentHeight));
            geometry = new(slotWidth, height, Math.Min(slotWidth, height) / 2);
        }
        else if (docked)
        {
            var contentWidth = variant switch
            {
                IslandPresentationVariant.Music => MusicCompact.IdealIslandWidth,
                IslandPresentationVariant.Activity => MeasureCompactWidth(ActivityCompact) + 2 * padding,
                IslandPresentationVariant.SingleFile or IslandPresentationVariant.MultipleFiles =>
                    MeasureCompactWidth(FileCompactContent) + 2 * padding,
                IslandPresentationVariant.Idle or IslandPresentationVariant.EmptyWake
                    when hasModuleText || IdleClock.Visibility == Visibility.Visible =>
                    Math.Max(slotHeight * IslandGeometry.EmptyCompactAspectRatio, MeasureCompactWidth(IdleContent) + 2 * padding),
                _ => slotHeight * IslandGeometry.EmptyCompactAspectRatio,
            };
            var width = Math.Min(slotWidth, Math.Max(slotHeight, contentWidth));
            geometry = new(width, slotHeight, Math.Min(width, slotHeight) / 2);
        }
        else
        {
            geometry = IslandGeometry.ForCompact(variant, hasModuleText, MusicCompact.IdealIslandWidth, MusicCompact.IdealIslandHeight);
            if (IdleClock.Visibility == Visibility.Visible)
                geometry = geometry with { Width = Math.Max(geometry.Width, MeasureCompactWidth(IdleClock) +
                    (hasModuleText ? geometry.Width + IdleContent.ColumnSpacing : 2 * padding)) };
            scale = OverlayPlacementPolicy.FitContentScale(_monitor.EffectiveWorkWidth, AvailableContentHeightPixels,
                _monitor.Scale, geometry.Width, geometry.Height, scale);
        }
        _compactSurface = new(geometry.Width * scale, geometry.Height * scale, geometry.Radius * scale);
        // The theme's minimum button dimensions can exceed a short or narrow taskbar.
        // Restore the theme values as soon as the window returns to floating placement.
        if (bounded)
        {
            CompactPanel.MinWidth = 0;
            CompactPanel.MinHeight = 0;
        }
        else
        {
            CompactPanel.ClearValue(FrameworkElement.MinWidthProperty);
            CompactPanel.ClearValue(FrameworkElement.MinHeightProperty);
        }
        CompactPanel.Padding = new Thickness(0);
        CompactPanel.HorizontalContentAlignment = _taskbarAnchor is { Centered: false } edge
            ? edge.FromRight ? HorizontalAlignment.Right : HorizontalAlignment.Left
            : HorizontalAlignment.Center;
        CompactPanel.VerticalContentAlignment = _taskbarAnchor is { } dock
            ? dock.FromBottom ? VerticalAlignment.Bottom : VerticalAlignment.Top
            : VerticalAlignment.Center;
        // Preserve fractional glyph advances and apply only the selected content scale in the slot.
        CompactContentRoot.UseLayoutRounding = !mediaCompact;
        CompactContentScaleHost.UseLayoutRounding = !mediaCompact;
        CompactContentScaleHost.Stretch = bounded && scale == 1 ? Stretch.None : Stretch.Uniform;
        CompactContentRoot.Padding = new Thickness(padding, 0, padding, 0);
        // A new line is measured before the spring's first tick. Keep the
        // live extent even in that layout pass, especially on a reversal.
        if (mediaCompact && bounded && _appliedSurface is { } current && CompactPanel.Visibility == Visibility.Visible)
            FitCompactMusicToFrame(current);
        else
        {
            CompactContentRoot.Width = geometry.Width;
            CompactContentRoot.Height = geometry.Height;
            CompactContentScaleHost.Width = _compactSurface.Width;
            CompactContentScaleHost.Height = _compactSurface.Height;
            MusicCompact.Width = bounded ? Math.Max(1, geometry.Width - padding * 2) : MusicCompact.IdealIslandWidth - 2 * CompactMusicMetrics.FloatingEndPadding;
            MusicCompact.Height = bounded ? geometry.Height : MusicCompact.IdealIslandHeight;
        }
        MusicCompact.HorizontalAlignment = HorizontalAlignment.Center;
        MusicCompact.RenderTransform = null;

        // The expanded page and assistive technology can still present text longer
        // than a narrow slot. A pointer user can read the untrimmed label in place.
        var fullText = bounded ? variant switch
        {
            IslandPresentationVariant.Activity => string.Concat(activity.Title, Environment.NewLine, activity.Detail),
            IslandPresentationVariant.SingleFile or IslandPresentationVariant.MultipleFiles => _viewModel.CompactFileTitle,
            IslandPresentationVariant.Idle when hasModuleText => ModuleCompactText.Text,
            _ => null,
        } : null;
        if (!Equals(ToolTipService.GetToolTip(CompactPanel), fullText))
        {
            ToolTipService.SetToolTip(CompactPanel, fullText);
            AutomationProperties.SetHelpText(CompactPanel, fullText ?? string.Empty);
        }
    }

    private void FitCompactMusicToFrame(OverlayFrameGeometry frame)
    {
        if ((!VerticalCompact && !_taskbarAnchor.HasValue) || MusicCompact.Visibility != Visibility.Visible ||
            CompactPanel.Visibility != Visibility.Visible) return;
        // The target stays independent of the animation. The star-sized lyric
        // viewport consumes the space between the stationary art and moving meter.
        var scale = _mediaViewModel.Settings.IslandAppearance.CompactScale;
        var compact = _presentedState == OverlayState.Compact;
        var width = VerticalCompact ? _compactSurface.Width :
            compact ? frame.WidthDips : Math.Min(frame.WidthDips, _compactSurface.Width);
        var height = !VerticalCompact ? _compactSurface.Height :
            compact ? frame.HeightDips : Math.Min(frame.HeightDips, _compactSurface.Height);
        var inner = Math.Max(1, width / scale - 2 * CompactContentRoot.Padding.Left);
        if (CompactContentScaleHost.Width != width) CompactContentScaleHost.Width = width;
        if (CompactContentScaleHost.Height != height) CompactContentScaleHost.Height = height;
        if (CompactContentRoot.Width != width / scale) CompactContentRoot.Width = width / scale;
        if (CompactContentRoot.Height != height / scale) CompactContentRoot.Height = height / scale;
        if (MusicCompact.Width != inner) MusicCompact.Width = inner;
        if (MusicCompact.Height != height / scale) MusicCompact.Height = height / scale;
        if (VerticalCompact) MusicCompact.ArrangeVerticalFrame(height / scale);
    }

    private double ArrangeSideDetails(IslandPresentationVariant variant, double width, double height,
        double padding, SystemActivityViewModel activity, bool hasModuleText)
    {
        var inset = CompactStackLayout.EndInset(width, padding);
        var stack = new CompactStackLayout(width - 2 * padding, height - 2 * inset, padding);
        var files = variant is IslandPresentationVariant.SingleFile or IslandPresentationVariant.MultipleFiles;
        var alert = variant == IslandPresentationVariant.Activity;
        var idle = variant is IslandPresentationVariant.Idle or IslandPresentationVariant.EmptyWake;
        SideLogo.Source = FileLogo.Source;
        SideLogo.Width = SideLogo.Height = Math.Max(0, Math.Min(width * 0.6, height - 2 * padding));
        SideGlyph.IconSize = files ? SideLogo.Width * 2 / 3 : SideLogo.Width;
        SideGlyph.SymbolKey = files ? FileChevron.SymbolKey : activity.SymbolKey;
        var clock = idle && IdleClock.Visibility == Visibility.Visible;
        SideTitle.Text = files ? _viewModel.CompactFileTitle : alert ? activity.Title : clock ? IdleClock.Text : string.Empty;
        SideDetail.Text = alert ? activity.Detail : idle && hasModuleText ? ModuleCompactText.Text : string.Empty;
        stack.Include(SideLogo, files || (idle && EmptyWakeLogo.Visibility == Visibility.Visible));
        stack.Include(SideGlyph, files || alert);
        stack.Include(SideTitle, !string.IsNullOrEmpty(SideTitle.Text));
        if (clock && SideTitle.Visibility == Visibility.Collapsed)
        {
            // Keep the user's local hour/minute and day-period text upright on narrow bars.
            var separator = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.TimeSeparator;
            if (separator.Length > 0) SideTitle.Text = IdleClock.Text.Replace(separator, "\n").Replace(' ', '\n');
            stack.Include(SideTitle, true);
        }
        stack.Include(SideDetail, !string.IsNullOrEmpty(SideDetail.Text));
        SideMeter.Width = width - 2 * padding;
        SideMeter.Value = activity.Percent;
        stack.Include(SideMeter, alert && activity.IsVolume);
        return stack.UsedHeight > 0 ? stack.UsedHeight + 2 * inset : width * IslandGeometry.EmptyCompactAspectRatio;
    }

    private static double DockedPadding(double width, double height) => CompactMusicMetrics.DockedPadding(width, height);

    private static double MeasureCompactWidth(FrameworkElement content)
    {
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return content.DesiredSize.Width;
    }

    private void ArrangeCompactAccessories(bool docked, double width, double height, bool hasModuleText, bool volume)
    {
        var iconSize = docked ? Math.Min(height * 0.6, width / 6) : 24;
        var spacing = docked ? iconSize / 3 : 12;
        FileIconColumn.Width = new GridLength(iconSize);
        FileLogo.Width = FileLogo.Height = iconSize;
        FileChevron.IconSize = docked ? iconSize * 2 / 3 : 16;
        FileCompactContent.ColumnSpacing = ActivityCompact.ColumnSpacing = spacing;
        ActivityGlyph.IconSize = iconSize;
        EmptyWakeLogo.Width = EmptyWakeLogo.Height = docked ? Math.Min(height * 0.6, width / 2) : 24;
        IdleContent.ColumnSpacing = hasModuleText && (EmptyWakeLogo.Visibility == Visibility.Visible ||
            IdleClock.Visibility == Visibility.Visible) ? (docked ? spacing / 2 : 8) : 0;

        // Keep notification title/body and the live volume meter on the surface.
        // Inline labels leave room below for the meter without changing either font.
        Grid.SetRow(ActivityDetail, docked ? 0 : 1);
        Grid.SetColumn(ActivityDetail, docked ? 1 : 0);
        ActivityLines.ColumnSpacing = docked ? spacing : 0;
        var titleShare = 1d;
        if (docked && !volume && ActivityCompact.Visibility == Visibility.Visible)
        {
            var title = MeasureCompactWidth(ActivityTitle);
            var detail = MeasureCompactWidth(ActivityDetail);
            // Preserve a glyph of each label when a long message takes most of the slot.
            var textSpace = Math.Max(1, width - 2 * DockedPadding(width, height) - iconSize - 2 * spacing);
            var titleMinimum = Math.Min(0.5, Math.Min(title, ActivityTitle.FontSize) / textSpace);
            var detailMinimum = Math.Min(0.5, Math.Min(detail, ActivityDetail.FontSize) / textSpace);
            titleShare = Math.Clamp(title / Math.Max(1, title + detail), titleMinimum, 1 - detailMinimum);
        }
        ActivityTitleColumn.Width = new GridLength(titleShare, GridUnitType.Star);
        ActivityDetailColumn.Width = !docked ? new GridLength(0) :
            volume ? GridLength.Auto : new GridLength(1 - titleShare, GridUnitType.Star);
        ActivityDetail.Margin = new Thickness(0, docked ? 0 : 3, 0, 0);
        Grid.SetRow(ActivityProgress, docked ? 1 : 2);
        ActivityProgress.Margin = new Thickness(0, docked ? 0 : 3, 0, 0);
    }
}
