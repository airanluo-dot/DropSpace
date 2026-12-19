using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using DropSpace.Core.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static DropSpace.Core.Media.MediaPlaybackState;

namespace DropSpace.Core.Tests;

public sealed partial class PlaybackReplayTests
{
    [TestMethod]
    public void AppleHandoffCannotMaskAnExplicitSeekOrFollowAnotherPublisher()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(71));
        time.At = .15;
        var b = time.Read(1, length: 219) with { TrackTitle = "B" };
        clock.Update(b);
        clock.AcceptSeek(b, TimeSpan.FromSeconds(71), time.GetUtcNow());
        time.At = .25;
        clock.Update(time.Read(71, length: 219) with { TrackTitle = "B" });
        Assert.IsFalse(clock.IsAwaitingSeek);
        Assert.IsTrue(clock.Position.TotalSeconds >= 71);
        time.At = .3;
        clock.Update(time.Read(0) with { TrackTitle = "C" });
        clock.Update(time.Read(71) with { TrackTitle = "C", SessionId = "two" });
        Assert.AreEqual(71, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void AppleSeekConfirmationCannotBeUndoneByTheOldCursorOrAnotherAcceptedTarget()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var start = time.Read(15);
        clock.Update(start);
        time.At = .02;
        clock.AcceptSeek(start, TimeSpan.FromSeconds(120), time.GetUtcNow());
        time.At = .08;
        clock.AcceptSeek(start, TimeSpan.FromSeconds(45), time.GetUtcNow());
        time.At = .2;
        clock.Update(time.Read(45));
        Assert.IsFalse(clock.IsAwaitingSeek);
        foreach (var (at, old) in new[] { (.27, 120), (.5, 15), (1, 16) })
        {
            time.At = at;
            var shown = clock.Position;
            clock.Update(time.Read(old));
            Assert.AreEqual(shown, clock.Position);
        }
        time.At = 1.2;
        clock.Update(time.Read(46));
        Assert.AreEqual(46, clock.Position.TotalSeconds, .001);
        time.At = 1.25;
        clock.Update(time.Read(12));
        Assert.AreEqual(12, clock.Position.TotalSeconds, .001);
        time.At += 2;
        clock.Update(time.Read(120));
        Assert.AreEqual(120, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void AppleLyricSeekRetainsTheFractionWhenOnlyWholeSecondsComeBack()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var start = time.Read(15);
        clock.Update(start);
        var song = LyricsParser.Parse("[01:15.00]previous\n[01:15.85]target\n[01:18.00]next", LyricsProviderKind.LocalLrc);
        var engine = new LyricsTimelineEngine();
        time.At = .5;
        clock.AcceptSeek(start, TimeSpan.FromSeconds(75.85), time.GetUtcNow());
        time.At += .16;
        var shown = clock.Position;
        clock.Update(time.Read(75));
        Assert.IsFalse(clock.IsAwaitingSeek);
        Assert.IsTrue(clock.Position >= shown);
        Assert.AreEqual("target", engine.GetFrame(song, clock.Position, 0).Line?.Text);
        time.At += .2;
        clock.Update(time.Read(76));
        Assert.AreEqual("target", engine.GetFrame(song, clock.Position, 0).Line?.Text);
        clock.Update(time.Read(43));
        Assert.AreEqual(43, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void AppleEmptyTimelineDoesNotRevokeAnAcceptedRequestOrEnableSeeking()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var start = time.Read(15);
        clock.Update(start);
        time.At = .5;
        clock.AcceptSeek(start, TimeSpan.FromSeconds(75), time.GetUtcNow());
        time.At = .6;
        var missing = time.Read(0);
        clock.Update(missing with { CanSeek = false, Timeline = missing.Timeline with { BoundsFromPreviousSnapshot = true } });
        Assert.IsTrue(clock.IsEstimated);
        Assert.IsFalse(clock.Session.CanSeek);
        Assert.IsTrue(clock.IsAwaitingSeek);
        Assert.AreEqual(75.1, clock.Position.TotalSeconds, .001);
        time.At = .7;
        clock.Update(time.Read(75));
        Assert.IsFalse(clock.IsEstimated);
        Assert.IsFalse(clock.IsAwaitingSeek);
        Assert.IsTrue(clock.Position.TotalSeconds >= 75.1);
    }

    [TestMethod]
    public void AnExternalRestartNearTheBeginningCanSettleWithoutPollingThePlayer()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(0));
        time.At = 2;
        clock.Update(time.Read(2));
        time.At = 2.2;
        clock.Update(time.Read(0));
        Assert.IsTrue(clock.HasProvisionalSample);
        time.At = 2.45;
        clock.Update(time.Read(0));
        time.At = 2.9;
        Assert.IsFalse(clock.ResolveProvisionalSample(), "A re-stamp cannot independently confirm the zero");
        time.At = 3.2;
        clock.Update(time.Read(1));
        Assert.IsFalse(clock.HasProvisionalSample);
        Assert.AreEqual(1, clock.Position.TotalSeconds, .001);

        // A sole report also takes effect even when the publisher stops
        // sending events. Recover its true age from the initial sample.
        time.At = 7.2;
        clock.Update(time.Read(5));
        time.At = 7.4;
        clock.Update(time.Read(0));
        time.At += .25;
        clock.Update(time.Read(0));
        time.At += 1.01;
        Assert.IsTrue(clock.ResolveProvisionalSample());
        Assert.IsFalse(clock.HasProvisionalSample);
        Assert.AreEqual(1.26, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void AppleOpeningDoesNotDelayARealPauseOrAConfirmedLocalSeek()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var playing = time.Read(6);
        clock.Update(playing);
        time.At = .25;
        clock.Update(time.Read(0));
        Assert.IsTrue(clock.HasProvisionalSample);
        clock.Update(time.Read(1, Paused));
        Assert.IsFalse(clock.HasProvisionalSample);
        Assert.AreEqual(1, clock.Position.TotalSeconds, .001);
        clock.Update(time.Read(1));
        time.At = 1;
        clock.AcceptSeek(clock.Session, TimeSpan.Zero, time.GetUtcNow());
        time.At = 1.1;
        clock.Update(time.Read(0));
        Assert.IsFalse(clock.HasProvisionalSample);
        Assert.IsFalse(clock.IsAwaitingSeek);
        Assert.IsTrue(clock.Position.TotalSeconds < .2);
        clock.Update(time.Read(0, Stopped));
        Assert.IsFalse(clock.Session.IsActive);
    }

    [TestMethod]
    public void PausedLyricSelectionIsNeverRoundedBackIntoThePreviousLine()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var paused = time.Read(10, Paused, start: 5);
        clock.Update(paused);
        var song = LyricsParser.Parse("[offset:250]\n[00:05.00]before\n[00:13.54]target\n[00:19.00]after", LyricsProviderKind.LocalLrc);
        var timeline = paused.Timeline;
        var seconds = LyricsDisplayPolicy.SeekSeconds(song.Lines[1].Start, timeline.Duration, 500);
        Assert.IsNotNull(seconds);
        var target = timeline.SeekPosition(seconds.Value);
        Assert.AreEqual(TimeSpan.FromMilliseconds(17_790), target);
        clock.AcceptSeek(paused, target, time.GetUtcNow());
        var frame = new LyricsTimelineEngine().GetFrame(song, clock.Position - timeline.Start, 500);
        Assert.AreEqual("target", frame.Line?.Text);
        Assert.IsNull(LyricsDisplayPolicy.SeekSeconds(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(200), 100));
        Assert.AreEqual(timeline.Start, timeline.SeekPosition(-1));
        Assert.AreEqual(timeline.End, timeline.SeekPosition(1000));
    }

    [TestMethod]
    public void AppleOpeningConfirmationCanArriveBeforeTheSeekCommandReturns()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var before = time.Read(4);
        clock.Update(before);
        time.At = .1;
        var sent = time.GetUtcNow();
        time.At = .15;
        clock.Update(time.Read(120));
        Assert.IsTrue(clock.HasProvisionalSample);
        time.At = .17;
        clock.AcceptSeek(before, TimeSpan.FromSeconds(120), sent);
        Assert.IsFalse(clock.HasProvisionalSample);
        Assert.IsFalse(clock.IsAwaitingSeek);
        Assert.AreEqual(120.02, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void RepeatedForwardSeekToANewPositionDoesNotWaitForTheEntireOpeningWindow()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(153));
        time.At = 1;
        clock.Update(time.Read(0) with { TrackTitle = "B" });
        time.At = 5;
        clock.Update(time.Read(4) with { TrackTitle = "B" });
        time.At += .3;
        clock.Update(time.Read(108) with { TrackTitle = "B" });
        Assert.IsTrue(clock.HasProvisionalSample);
        time.At += .1;
        clock.Update(time.Read(108) with { TrackTitle = "B" });
        Assert.IsFalse(clock.HasProvisionalSample);
        Assert.AreEqual(108.1, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void AnExpiredSupersededRequestCannotMaskAnIndependentReposition()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var before = time.Read(10, Paused);
        clock.Update(before);
        clock.AcceptSeek(before, TimeSpan.FromSeconds(54), time.GetUtcNow());
        time.At = .1;
        clock.AcceptSeek(before, TimeSpan.FromSeconds(118), time.GetUtcNow());
        time.At = 10;
        Assert.IsTrue(clock.IsSeekEstimate);
        clock.Update(time.Read(54, Paused));
        Assert.AreEqual(54, clock.Position.TotalSeconds, .001);
        Assert.IsFalse(clock.IsSeekEstimate);
    }
}
