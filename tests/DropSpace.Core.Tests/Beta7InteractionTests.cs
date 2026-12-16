using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;
using DropSpace.Core.Widgets;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DropSpace.Core.Tests;

[TestClass]
public sealed class Beta7InteractionTests
{
    [TestMethod]
    public void TwoRowsAndAllWidgetSizesSurviveNormalization()
    {
        var layout = WidgetLayout.Default;
        Assert.AreEqual(layout, WidgetLayoutPolicy.Normalize(layout));
        var cards = layout.Expanded;
        Assert.AreEqual(new WidgetPlacement(NativeWidgetId.Clock, 0, 0, 2, 2), cards[0]);
        Assert.AreEqual(new WidgetPlacement(NativeWidgetId.Calendar, 2, 0, 2, 1), cards[1]);
        Assert.AreEqual(new WidgetPlacement(NativeWidgetId.ResourceUsage, 2, 1, 2, 1), cards[2]);
        Assert.IsTrue(cards.Any(card => card.Id == NativeWidgetId.MusicWindow));
        for (var x = 4; x < 8; x++)
            for (var y = 0; y < 2; y++)
                Assert.IsTrue(cards.Any(card => card.Column == x && card.Row == y && card.ColumnSpan == 1 && card.RowSpan == 1));
        Assert.AreEqual(11, cards.Count);

        foreach (var id in Enum.GetValues<NativeWidgetId>())
        {
            var original = new WidgetLayout([new(id, 5, 2, 1, 1)], layout.Compact);
            foreach (var size in new WidgetSize[] { new(1, 1), new(2, 1), new(2, 2) })
            {
                var target = new WidgetPlacement(id, 5, 2, size.Columns, size.Rows);
                Assert.IsTrue(WidgetLayoutPolicy.TryMoveOrResize(original, target, out var resized));
                Assert.AreEqual(target, WidgetLayoutPolicy.Normalize(resized).Expanded.Single());
            }
        }
    }

    [TestMethod]
    [DataRow(1.0)]
    [DataRow(1.25)]
    [DataRow(1.5)]
    [DataRow(2.0)]
    public void DragAndReopenUseTheSamePhysicalCapsuleAndOnlyAvoidOccupiedEdges(double dpi)
    {
        int Pixels(double dips) => (int)Math.Round(dips * dpi);
        var work = new OverlayPlacementRequest(-Pixels(1280), -83, Pixels(1280), Pixels(840),
            dpi, FileDragWakeMode.Disabled, HostWidthDips: 800, HostHeightDips: 638,
            SurfaceWidthDips: 105, SurfaceHeightDips: 40, ExpandedWidthDips: 560, ExpandedHeightDips: 340);
        var edit = new OverlayPlacementEditSession();
        // A mouse supplies absolute pixel locations. Snap the initial point
        // before subtracting them, including at fractional desktop scales.
        var start = new OverlayCustomPlacement(640, Pixels(250) / dpi);
        foreach (var x in new[] { -100, 420, 1390 })
        foreach (var y in new[] { -100, 300, 950 })
        {
            edit.Arm(start, start);
            Assert.IsTrue(edit.TryBeginDrag(new(0, 0)));
            var point = edit.Move(new(Pixels(x) - Pixels(start.X), Pixels(y) - Pixels(start.Y)), dpi);
            var preview = OverlayPlacementPolicy.Resolve(work, OverlayPlacementMode.Custom, point);
            edit.ApplyProjection(preview.CompactPosition!);
            edit.EndDrag();
            var saved = OverlayPlacementPolicy.Resolve(work, OverlayPlacementMode.Custom, edit.Commit());
            Assert.AreEqual(preview.Anchor, saved.Anchor);
            Assert.AreEqual(preview.CompactPosition, saved.CompactPosition);
            var anchor = saved.Anchor!.Value;
            Assert.AreEqual(x == 420, anchor.Centered);
            Assert.AreEqual(x == 1390, anchor.FromRight);
            Assert.AreEqual(y == 950, anchor.FromBottom);
            foreach (var step in new[] { 0, 15, 67, 100, 49, 0 })
            {
                var pose = OverlayMotionValues.Hidden with { Width = 105 + 4.55 * step, Height = 40 + 3 * step, DropTargetScale = 1 };
                var frame = OverlayFrameGeometry.Create(pose, 800, dpi, anchor).Region;
                var left = saved.HostLeftPixels - work.WorkLeftPixels + frame.LeftPixels;
                var top = saved.HostTopPixels - work.WorkTopPixels + frame.TopPixels;
                if (x < 0) Assert.AreEqual(0, left);
                else if (x > 1280) Assert.AreEqual(work.WorkWidthPixels, left + frame.WidthPixels);
                else Assert.AreEqual(Pixels(x), left + frame.WidthPixels / 2, 1);
                if (y > 840) Assert.AreEqual(work.WorkHeightPixels, top + frame.HeightPixels);
                else Assert.AreEqual(Pixels(Math.Max(0, y)), top);
            }
        }
    }

    [TestMethod]
    public void SeekInvertsOnlyTheDisplayDelayAndRejectsInvalidRanges()
    {
        var file = LyricsParser.Parse("[offset:250]\n[00:10.00]First\n[00:20.00]Second", LyricsProviderKind.LocalLrc);
        var start = file.Lines[0].Start;
        var duration = TimeSpan.FromSeconds(30);
        Assert.AreEqual(9.25, LyricsDisplayPolicy.SeekSeconds(start, duration, 500));
        Assert.AreEqual(10.25, LyricsDisplayPolicy.SeekSeconds(start, duration, -500));
        Assert.AreEqual(0d, LyricsDisplayPolicy.SeekSeconds(start, duration, 11000));
        Assert.IsNull(LyricsDisplayPolicy.SeekSeconds(start, TimeSpan.Zero, 0));
        Assert.IsNull(LyricsDisplayPolicy.SeekSeconds(start, duration, -22000));
    }

    [TestMethod]
    public void DisplayPreferencesMergeIndependentlyWithoutRestartingTranslation()
    {
        var fresh = new AppSettings();
        Assert.IsTrue(fresh.Lyrics is { ShowMusicWindowTranslation: true, SecondaryLyrics: true,
            AiTranslationEnabled: true, TranslationSource: LyricsTranslationSource.BuiltIn });
        var window = fresh with { Lyrics = fresh.Lyrics with { ShowMusicWindowTranslation = false } };
        var island = fresh with { Lyrics = fresh.Lyrics with { SecondaryLyrics = false } };
        var merged = SettingsChangePolicy.Merge(fresh, window, island);
        Assert.IsTrue(merged.Lyrics is { ShowMusicWindowTranslation: false, SecondaryLyrics: false, AiTranslationEnabled: true });
        Assert.IsFalse(LyricsReloadPolicy.RequiresReload(fresh, merged));
        Assert.IsTrue(LyricsReloadPolicy.RequiresReload(fresh, fresh with { Lyrics = fresh.Lyrics with { AiTranslationEnabled = false } }));
    }
}
