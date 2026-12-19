using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using DropSpace.Core.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static DropSpace.Core.Media.MediaPlaybackState;

namespace DropSpace.Core.Tests;

public sealed partial class PlaybackReplayTests
{
    [TestMethod]
    public void LateAppleSecondsDoNotRewindAWordOrKeepAnUnconfirmedLeadForever()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(34, Paused));
        time.At = 12;
        clock.Update(time.Read(34, stamp: 0));
        time.At = 15.2;
        var shown = clock.Position;
        clock.Update(time.Read(35));
        Assert.AreEqual(shown, clock.Position);
        time.At = 16.35;
        clock.Update(time.Read(36, Paused));
        clock.Update(time.Read(37));
        clock.Update(time.Read(37, Paused));
        time.At += .1;
        clock.Update(time.Read(38, Paused));
        Assert.AreEqual(38.35, clock.Position.TotalSeconds, .001);

        // A real stall has the same first late tick, but the next ticks
        // confirm that playback really is behind. Converge without jumping.
        clock.Update(time.Read(38));
        for (var i = 1; i <= 14; i++)
        {
            time.At = 16.45 + 1.5 + i;
            shown = clock.Position;
            clock.Update(time.Read(38 + i));
            Assert.IsTrue(clock.Position >= shown, $"reversed at {i}");
            time.At += .2;
            Assert.IsTrue(clock.Position > shown, $"stalled at {i}");
        }
        Assert.AreEqual(52.2, clock.Position.TotalSeconds, .001);
        clock.Update(time.Read(51));
        Assert.AreEqual(51, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void RestoredAppleTimestampAndLaterCreditsKeepTheSamePlayingSecond()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(30));
        time.At = .85;
        clock.Update(time.Read(30) with { AlbumTitle = "Album" });
        Assert.AreEqual(30.85, clock.Position.TotalSeconds, .001);
        time.At = 1;
        clock.Update(time.Read(31) with { AlbumTitle = "Album" });
        time.At = 2;
        var missing = time.Read(0) with { AlbumTitle = "Album" };
        clock.Update(missing with { Timeline = missing.Timeline with { BoundsFromPreviousSnapshot = true } });
        Assert.IsTrue(clock.IsEstimated);
        time.At = 2.1;
        clock.Update(time.Read(31) with { AlbumTitle = "Album" });
        Assert.AreEqual(32.1, clock.Position.TotalSeconds, .001);
        Assert.IsFalse(clock.IsEstimated);
        clock.Update(time.Read(0) with { AlbumTitle = "Album" });
        Assert.AreEqual(TimeSpan.Zero, clock.Position);
    }

    [TestMethod]
    [DataRow(.35, 2)]
    [DataRow(1.1, 3)]
    public void AppleResetBeforeTitleSurvivesAnUpdatedStampOrAdvancingCounter(double age, int report)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(270));
        time.At = .2;
        clock.Update(time.Read(2, length: 210));
        time.At += age;
        clock.Update(time.Read(report, length: 210) with { TrackTitle = "B" });
        Assert.IsFalse(clock.IsEstimated);
        Assert.AreEqual(2 + age, clock.Position.TotalSeconds, .001);
        time.At += .12;
        clock.Update(time.Read(report, length: 210) with { TrackTitle = "B", AlbumTitle = "Album" });
        Assert.AreEqual(2 + age + .12, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void AppleChangingLengthAndTitleTogetherCannotCarryAnOutgoingTick()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(221));
        time.At = 1.2;
        clock.Update(time.Read(222, length: 214) with { TrackTitle = "B" });
        Assert.IsTrue(clock.IsEstimated);
        Assert.AreEqual(TimeSpan.Zero, clock.Position);
        time.At = 1.25;
        clock.Update(time.Read(3, length: 214) with { TrackTitle = "B" });
        Assert.IsFalse(clock.IsEstimated);
        Assert.AreEqual(3, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    [DataRow(false, 282)]
    [DataRow(true, 214)]
    public void ReissuedAppleCounterCannotReplaceTheConfirmedSong(bool resetFirst, int echoLength)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(181));
        time.At = .1;
        var b = time.Read(3, length: 214) with { TrackTitle = "B" };
        clock.Update(resetFirst ? b with { TrackTitle = "track" } : b);
        time.At = .25;
        clock.Update(time.Read(3, length: 214) with { TrackTitle = "B" });
        time.At = .55;
        clock.Update(time.Read(182, length: echoLength) with { TrackTitle = "B" });
        Assert.AreEqual(3.45, clock.Position.TotalSeconds, .001);
        Assert.IsTrue(b.IsSameTrack(clock.Session));
        Assert.AreEqual(b.Timeline.Duration, clock.Session.Timeline.Duration);
        time.At = 1.1;
        clock.Update(time.Read(4, length: 214) with { TrackTitle = "B" });
        Assert.AreEqual(4, clock.Position.TotalSeconds, .001);

        // A real seek to a different position and a later return to the
        // outgoing second must not be blocked by the split track change.
        time.At = 1.15;
        clock.Update(time.Read(89, length: 214) with { TrackTitle = "B" });
        Assert.AreEqual(89, clock.Position.TotalSeconds, .001);
        time.At += 4;
        clock.Update(time.Read(181, length: 214) with { TrackTitle = "B" });
        Assert.AreEqual(181, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    [DataRow("previous")]
    [DataRow("restart")]
    [DataRow("earlier")]
    [DataRow("mixed")]
    [DataRow("length")]
    [DataRow("opening")]
    public void AppleOpeningKeepsTheSameLyricsThroughSixContradictoryBursts(string kind)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var lyrics = LyricsParser.Parse(string.Join("\n", Enumerable.Range(0, 31).Select(i =>
            $"[00:{i:00}.00]<00:{i:00}.00>one<00:{i:00}.50>two")), LyricsProviderKind.LocalLrc);
        var engine = new LyricsTimelineEngine();
        if (kind != "opening") clock.Update(time.Read(210));
        time.At = .25;
        MediaSessionSnapshot Song(int position) => time.Read(position, length: 195) with { TrackTitle = "B", CanSeek = false };
        var first = Song(0);
        clock.Update(first);
        for (int frame = 1; frame <= 1500; frame++)
        {
            double elapsed = frame / 50d;
            time.At = .25 + elapsed;
            var second = frame / 50;
            var width = 4 * second;
            if (second is >= 1 and <= 6 && frame % 50 >= 9 && frame % 50 < 9 + width)
            {
                var glitch = kind switch
                {
                    "previous" => time.Read(210 + second) with { TrackTitle = "B", CanSeek = false },
                    "restart" => Song(0),
                    "earlier" => Song(second - 1),
                    "mixed" => Song(0) with { PlaybackState = MediaPlaybackState.Unknown },
                    "length" => time.Read(second) with { TrackTitle = "B", CanSeek = false },
                    _ => Song(165),
                };
                if (frame % 50 is 9 or 11 or 13) clock.Update(glitch);
            }
            else if (frame % 50 is 0 or 15 or 30 or 45 || frame % 50 == 9 + width) clock.Update(Song(second));
            clock.ResolveProvisionalSample();

            Assert.IsTrue(clock.Session.IsSameTrack(first), $"unexpected reload at {elapsed}");
            Assert.AreEqual(elapsed, clock.Position.TotalSeconds, .001, $"at {elapsed}");
            var cue = engine.GetFrame(lyrics, clock.Position, 0, out var index);
            Assert.AreEqual(second, index, $"line at {elapsed}");
            Assert.AreEqual(frame % 50 < 25 ? 0 : 1, cue.WordIndex, $"word at {elapsed}");
        }
    }

    [TestMethod]
    public void ABriefReturnOfTheOldTitleCannotCancelTheNewRecording()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var previous = time.Read(209);
        clock.Update(previous);
        time.At = .2;
        var b = time.Read(0, length: 230) with { TrackTitle = "B", AlbumTitle = "Album" };
        clock.Update(b);
        time.At += 2;
        var playing = time.Read(2, length: 230) with { TrackTitle = "B", AlbumTitle = "Album" };
        clock.Update(playing);
        time.At += .05;
        clock.Update(playing with { TrackTitle = previous.TrackTitle, LastUpdated = time.GetUtcNow() });
        Assert.IsTrue(clock.Session.IsSameTrack(playing));
        time.At += .05;
        clock.Update(time.Read(211) with { TrackTitle = previous.TrackTitle });
        Assert.IsTrue(clock.Session.IsSameTrack(playing));
        time.At += .5;
        clock.Update(time.Read(2, length: 230) with { TrackTitle = "" });
        Assert.IsTrue(clock.Session.IsSameTrack(playing));
        time.At += .05;
        clock.Update(time.Read(2, length: 230) with { TrackTitle = "B" });
        Assert.IsTrue(clock.Session.IsSameTrack(playing));
        time.At += .15;
        clock.Update(time.Read(2, length: 230) with { TrackTitle = "B", AlbumTitle = "Album" });
        Assert.AreEqual(2.8, clock.Position.TotalSeconds, .001);
        Assert.IsFalse(clock.HasProvisionalSample);

        // Re-selecting the previous song at its beginning is a real change.
        time.At += .1;
        clock.Update(time.Read(0));
        Assert.IsTrue(clock.Session.IsSameTrack(previous));
        Assert.AreEqual(TimeSpan.Zero, clock.Position);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(10)]
    [DataRow(200)]
    [DataRow(420)]
    public void AFullIntervalBetweenTheBadAndGoodSamplesCannotShiftTheRestOfTheSong(int restampMs)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(185));
        time.At = .2;
        void Publish(int seconds) => clock.Update(time.Read(seconds, length: 210) with { TrackTitle = "B", CanSeek = false });
        Publish(0);
        for (int i = 1; i <= 6; i++)
        {
            time.At = .2 + i;
            Publish(i);
            time.At += .1;
            Publish(0);
            time.At += .04;
            Publish(0);
            for (var ms = 150; ms < 950; ms += 10)
            {
                time.At = .2 + i + ms / 1000d;
                clock.ResolveProvisionalSample();
                if (restampMs > 0 && (ms - 100) % restampMs == 0 && (restampMs != 10 || ms <= 400))
                    Publish(0);
                Assert.AreEqual(i + ms / 1000d, clock.Position.TotalSeconds, .001);
            }
            time.At = .2 + i + .95;
            Publish(i);
        }
        for (int i = 7; i <= 180; i++)
        {
            time.At = .2 + i + .9;
            Publish(i);
            Assert.AreEqual(i + .9, clock.Position.TotalSeconds, .001, $"at {i}s");
        }
    }

    [TestMethod]
    public void AStaleZeroOnAttachCannotStartAppleMusicHalfwayThroughAVerse()
    {
        var time = new Replay { At = 32 };
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(0, stamp: 0));
        Assert.AreEqual(TimeSpan.Zero, clock.Position);
        time.At += 1;
        clock.Update(time.Read(1));
        Assert.AreEqual(1, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void RepeatedInitialZerosAndALateStartSettleOnTheNextPlayingSeconds()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var previous = TimeSpan.Zero;
        for (int i = 0; i <= 500; i++)
        {
            time.At = i / 100d;
            if (i <= 200 && i % 20 == 0) clock.Update(time.Read(0));
            if (i >= 210 && i % 100 == 10) clock.Update(time.Read((i - 110) / 100));
            var shown = clock.Position;
            Assert.IsTrue(shown >= previous, $"reversed at {i}");
            previous = shown;
            if (i == 245) Assert.IsTrue(shown.TotalSeconds is >= 1 and < 2);
        }
        Assert.AreEqual(3.9, clock.Position.TotalSeconds, .05);
    }

    [TestMethod]
    public void SleepDoesNotConfirmADisputedOpeningSample()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(0));
        time.At = 1;
        clock.Update(time.Read(1));
        time.At = 1.15;
        clock.Update(time.Read(0));
        Assert.IsTrue(clock.HasProvisionalSample);
        time.At += .1;
        clock.SetSuspended(true);
        time.At += 120;
        clock.SetSuspended(false);
        Assert.IsFalse(clock.ResolveProvisionalSample());
        Assert.AreEqual(1.25, clock.Position.TotalSeconds, .001);
        clock.Update(time.Read(1));
        Assert.AreEqual(1.25, clock.Position.TotalSeconds, .001);
    }
}
