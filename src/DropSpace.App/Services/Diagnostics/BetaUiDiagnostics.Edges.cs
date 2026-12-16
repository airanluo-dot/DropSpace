using DropSpace.App.ViewModels;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Island;
using DropSpace.Core.Overlay;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.App.Services.Diagnostics;

internal static partial class BetaUiDiagnostics
{
    // Synthetic free slots on one actual monitor. Never move Explorer or change
    // user preferences. Observe the production window through rapid retargets.
    private static async Task CheckIslandEdgesAsync(OverlayWindow overlay, MonitorDescriptor monitor,
        OverlayViewModel view, IslandExperienceCoordinator island, MediaViewModel media,
        IAppStringLocalizer strings, BetaUiDiagnosticReceipt receipt, CancellationToken token)
    {
        await view.RefreshRecentItemsAsync(token);
        var settings = media.Settings;
        void Present(OverlayState state) => overlay.ApplySnapshot(view.Snapshot with { State = state },
            true, true, view.FileDragWakeMode, view.GetOverlayPlacement(overlay.MonitorId));

        async Task Check(string name, TaskbarEdge? edge, IslandPage page, string collapse, string expand)
        {
            Stage(receipt, "edge-" + name);
            media.Settings = settings with { IslandAppearance = settings.IslandAppearance with { TaskbarLeft = edge.HasValue } };
            if (edge is { } side)
            {
                var work = TaskbarBand.Work(side, monitor);
                var band = work with { Inner = work.Outer - 48 };
                overlay.UpdateTaskbarLayout(new(monitor, side, band, true, false,
                    new(band.Start + 48, band.End - 48, null), 36, 4, 4));
            }
            island.Open(page);
            Present(OverlayState.Expanded);
            var expected = ("chevron." + collapse, "chevron." + expand);
            Require(overlay.DiagnosticChevrons == expected, name + " had stale icons before layout.");
            var frames = 0;
            var incorrect = 0;
            void OnFrame(object? sender, object args)
            {
                frames++;
                if (overlay.DiagnosticChevrons != expected) incorrect++;
            }
            CompositionTarget.Rendering += OnFrame;
            try
            {
                await WaitForTimerRenderingAsync(token);
                Present(OverlayState.Compact);
                await WaitForTimerRenderingAsync(token);
                Present(OverlayState.Expanded);
                await WaitForTimerPresentationAsync(overlay, name, receipt, token);
            }
            finally { CompositionTarget.Rendering -= OnFrame; }

            var button = Descendants(overlay.Content).OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "IslandCollapse");
            if (page is IslandPage.Files or IslandPage.Clipboard)
            {
                var clipboard = page == IslandPage.Clipboard;
                var hint = Descendants(overlay.Content).OfType<TextBlock>()
                    .Single(t => t.Name == (clipboard ? "ClipboardEmptyHint" : "EmptySpaceHintText"));
                await WaitAtStageAsync(receipt, "edge-empty-" + name, () => hint.Visibility == Visibility.Visible &&
                    hint.ActualWidth > 0 && hint.ActualHeight > 0 && !hint.IsHitTestVisible &&
                    hint.Text == strings.Get(clipboard ? "ClipboardPaused" : "EmptySpaceTitle"), token);
            }
            var toolbar = overlay.ObserveIslandToolbar();
            receipt.Observations.Add(new { name, syntheticDock = edge?.ToString(), frames, incorrect, toolbar });
            await CaptureDesktopAsync(overlay, null, name, receipt, token);
            await CaptureAsync(overlay.DiagnosticSurface, name, receipt, token);
            Require(frames > 0 && incorrect == 0 && overlay.DiagnosticChevrons == expected,
                name + " changed direction during the transition.");
            Require(button.IsEnabled && button.IsTabStop && button.ActualWidth == 36 && button.ActualHeight == 36 &&
                !string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)), name + " lost its accessible collapse action.");
        }

        try
        {
            await Check("floating", null, IslandPage.Widgets, "up", "down");
            await Check("bottom", TaskbarEdge.Bottom, IslandPage.Files, "down", "up");
            await Check("right", TaskbarEdge.Right, IslandPage.Music, "right", "left");
            await Check("left", TaskbarEdge.Left, IslandPage.Clipboard, "left", "right");
            await Check("top", TaskbarEdge.Top, IslandPage.Widgets, "up", "down");
            await Check("undocked", null, IslandPage.Files, "up", "down");
        }
        finally { media.Settings = settings; }
    }
}
