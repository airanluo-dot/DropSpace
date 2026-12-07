using DropSpace.App.ViewModels;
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
        if (_taskbarAnchor.HasValue && _isVisible && CompactPanel.Visibility == Visibility.Visible)
            OnMediaGeometryChanged(sender, EventArgs.Empty);
    }

    private void PrepareCompactMediaLayout()
    {
        var pixelsPerContentDip = _monitor.Scale * _mediaViewModel.Settings.IslandAppearance.CompactScale;
        var docked = _taskbarAnchor.HasValue;
        var width = AvailableCompactWidthPixels / pixelsPerContentDip;
        var height = docked ? AvailableCompactHeightPixels / pixelsPerContentDip : 0;
        MusicCompact.SetTaskbarLayout(height, docked ? DockedPadding(width, height) : 0);
        MusicCompact.SetAvailableWidth(width - (docked ? 0 : 36));
    }

    private void ApplyCompactContentLayout(IslandPresentationVariant variant, bool hasModuleText, bool mediaCompact)
    {
        var docked = _taskbarAnchor.HasValue;
        var scale = _mediaViewModel.Settings.IslandAppearance.CompactScale;
        var pixelsPerContentDip = _monitor.Scale * scale;
        var slotWidth = AvailableCompactWidthPixels / pixelsPerContentDip;
        var slotHeight = AvailableCompactHeightPixels / pixelsPerContentDip;
        var padding = docked ? DockedPadding(slotWidth, slotHeight) : mediaCompact ? 14d : 18d;
        var activity = (SystemActivityViewModel)ActivityCompact.DataContext;
        ArrangeCompactAccessories(docked, slotWidth, slotHeight, hasModuleText, activity.IsVolume);

        IslandGeometry geometry;
        if (docked)
        {
            var contentWidth = variant switch
            {
                IslandPresentationVariant.Music => MusicCompact.IdealIslandWidth,
                IslandPresentationVariant.Activity => MeasureCompactWidth(ActivityCompact) + 2 * padding,
                IslandPresentationVariant.SingleFile or IslandPresentationVariant.MultipleFiles =>
                    MeasureCompactWidth(FileCompactContent) + 2 * padding,
                IslandPresentationVariant.Idle when hasModuleText => MeasureCompactWidth(ModuleCompactText) + 2 * padding,
                _ => slotHeight * IslandGeometry.EmptyCompactAspectRatio,
            };
            var width = Math.Min(slotWidth, Math.Max(slotHeight, contentWidth));
            geometry = new(width, slotHeight, Math.Min(width, slotHeight) / 2);
        }
        else
        {
            geometry = IslandGeometry.ForCompact(variant, hasModuleText, MusicCompact.IdealIslandWidth, MusicCompact.IdealIslandHeight);
            scale = OverlayPlacementPolicy.FitContentScale(_monitor.EffectiveWorkWidth, AvailableContentHeightPixels,
                _monitor.Scale, geometry.Width, geometry.Height, scale);
        }
        _compactSurface = new(geometry.Width * scale, geometry.Height * scale, geometry.Radius * scale);
        // The theme's minimum button dimensions can exceed a short or narrow taskbar.
        // Restore the theme values as soon as the window returns to floating placement.
        if (docked)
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
        // Preserve fractional glyph advances and apply only the selected content scale in the slot.
        CompactContentRoot.UseLayoutRounding = !mediaCompact;
        CompactContentScaleHost.UseLayoutRounding = !mediaCompact;
        CompactContentScaleHost.Stretch = docked && scale == 1 ? Stretch.None : Stretch.Uniform;
        CompactContentRoot.Width = geometry.Width;
        CompactContentRoot.Height = geometry.Height;
        CompactContentRoot.Padding = new Thickness(padding, 0, padding, 0);
        CompactContentScaleHost.Width = _compactSurface.Width;
        CompactContentScaleHost.Height = _compactSurface.Height;
        MusicCompact.Width = docked ? Math.Max(1, geometry.Width - padding * 2) : MusicCompact.IdealIslandWidth - 28;
        MusicCompact.Height = docked ? geometry.Height : MusicCompact.IdealIslandHeight;
        MusicCompact.HorizontalAlignment = HorizontalAlignment.Center;
        MusicCompact.RenderTransform = null;

        // The expanded page and assistive technology can still present text longer
        // than a narrow slot. A pointer user can read the untrimmed label in place.
        var fullText = docked ? variant switch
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

    private static double DockedPadding(double width, double height) => Math.Min(height / 4, width / 20);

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
        FileChevron.FontSize = docked ? iconSize * 2 / 3 : 16;
        FileCompactContent.ColumnSpacing = ActivityCompact.ColumnSpacing = spacing;
        ActivityGlyph.FontSize = iconSize;
        EmptyWakeLogo.Width = EmptyWakeLogo.Height = docked ? Math.Min(height * 0.6, width / 2) : 24;
        if (hasModuleText && EmptyWakeLogo.Visibility == Visibility.Visible)
            ModuleCompactText.Margin = new Thickness(EmptyWakeLogo.Width + (docked ? spacing / 2 : 8), 0, 0, 0);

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
