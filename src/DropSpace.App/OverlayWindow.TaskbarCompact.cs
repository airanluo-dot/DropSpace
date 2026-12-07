using DropSpace.App.ViewModels;
using DropSpace.Core.Island;
using DropSpace.Core.Overlay;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.App;

public sealed partial class OverlayWindow
{
    private void PrepareCompactMediaLayout()
    {
        var pixelsPerContentDip = _monitor.Scale * _mediaViewModel.Settings.IslandAppearance.CompactScale;
        var docked = _taskbarAnchor.HasValue;
        MusicCompact.SetTaskbarHeight(docked ? AvailableCompactHeightPixels / pixelsPerContentDip : 0);
        MusicCompact.SetAvailableWidth(AvailableCompactWidthPixels / pixelsPerContentDip - (docked ? 0 : 36));
    }

    private void ApplyCompactContentLayout(IslandPresentationVariant variant, bool hasModuleText, bool mediaCompact)
    {
        var (width, height, radius) = IslandGeometry.ForCompact(variant, hasModuleText,
            MusicCompact.IdealIslandWidth, MusicCompact.IdealIslandHeight);
        var docked = _taskbarAnchor.HasValue;
        var scale = _mediaViewModel.Settings.IslandAppearance.CompactScale;
        var padding = mediaCompact ? 14d : 18d;
        if (docked)
        {
            // Constrain the layout in content DIPs before applying the user's compact scale.
            // The slot sets the body height. It never supplies an additional font scale.
            var pixelsPerContentDip = _monitor.Scale * scale;
            width = Math.Min(width, AvailableCompactWidthPixels / pixelsPerContentDip);
            height = AvailableCompactHeightPixels / pixelsPerContentDip;
            radius = Math.Min(width, height) / 2;
            padding = Math.Min(padding, width * 0.05);
        }
        else
        {
            scale = OverlayPlacementPolicy.FitContentScale(_monitor.EffectiveWorkWidth, AvailableContentHeightPixels,
                _monitor.Scale, width, height, scale);
        }
        _compactSurface = new(width * scale, height * scale, radius * scale);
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
        CompactContentRoot.Width = width;
        CompactContentRoot.Height = height;
        CompactContentRoot.Padding = new Thickness(padding, 0, padding, 0);
        CompactContentScaleHost.Width = _compactSurface.Width;
        CompactContentScaleHost.Height = _compactSurface.Height;
        MusicCompact.Width = docked ? Math.Max(1, width - padding * 2) : MusicCompact.IdealIslandWidth - 28;
        MusicCompact.Height = docked ? height : MusicCompact.IdealIslandHeight;
        MusicCompact.HorizontalAlignment = HorizontalAlignment.Center;
        MusicCompact.RenderTransform = null;

        var iconSize = docked ? Math.Min(24, Math.Min(height, width * 0.16)) : 24;
        FileIconColumn.Width = new GridLength(iconSize);
        FileLogo.Width = FileLogo.Height = iconSize;
        FileChevron.FontSize = Math.Min(16, iconSize);
        FileCompactContent.ColumnSpacing = ActivityCompact.ColumnSpacing = docked ? Math.Min(8, width * 0.025) : 12;
        ActivityGlyph.FontSize = iconSize;
        EmptyWakeLogo.Width = EmptyWakeLogo.Height = docked ? Math.Min(24, Math.Min(height, width / 2)) : 24;
        if (hasModuleText && EmptyWakeLogo.Visibility == Visibility.Visible)
            ModuleCompactText.Margin = new Thickness(EmptyWakeLogo.Width + (docked ? 4 : 8), 0, 0, 0);

        // Keep notification title/body and the live volume meter on the surface.
        // Inline labels leave room below for the meter without changing either font.
        var activity = (SystemActivityViewModel)ActivityCompact.DataContext;
        Grid.SetRow(ActivityDetail, docked ? 0 : 1);
        Grid.SetColumn(ActivityDetail, docked ? 1 : 0);
        ActivityLines.ColumnSpacing = docked ? Math.Min(8, width * 0.025) : 0;
        ActivityDetailColumn.Width = !docked ? new GridLength(0) :
            activity.IsVolume ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ActivityDetail.Margin = new Thickness(0, docked ? 0 : 3, 0, 0);
        Grid.SetRow(ActivityProgress, docked ? 1 : 2);
        ActivityProgress.Margin = new Thickness(0, docked ? 0 : 3, 0, 0);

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
}
