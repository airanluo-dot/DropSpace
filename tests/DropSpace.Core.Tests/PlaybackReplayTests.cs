using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using DropSpace.Core.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static DropSpace.Core.Media.MediaPlaybackState;

namespace DropSpace.Core.Tests;

[TestClass]
public sealed class PlaybackReplayTests
{
    private const string Apple = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";
    private const string CloudMusic = "cloudmusic.exe";

    private sealed class Replay(string app = Apple) : TimeProvider
    {
        public double At { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => TimeSpan.FromSeconds(At).Ticks;
        public static DateTimeOffset Utc(double seconds) => DateTimeOffset.UnixEpoch.AddDays(20000).AddSeconds(seconds);
        public override DateTimeOffset GetUtcNow() => Utc(At);

        public MediaSessionSnapshot Read(double seconds, MediaPlaybackState state = Playing,
            double? stamp = null, double rate = 1, double start = 0, double length = 282) =>
            MediaSessionSnapshot.Empty with
            {
                SessionId = "one", SourceAppUserModelId = app, TrackTitle = "track",
                CanSeek = true, PlaybackState = state, LastUpdated = GetUtcNow(),
                Timeline = new(TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(start),
                    TimeSpan.FromSeconds(start + length), rate, Utc(stamp ?? At)),
            };
    }

    [TestMethod]
    [DataRow(279.75, 2.25)] // natural change
    [DataRow(84, 1.75)]    // manual skip
    public void AppleNewPositionCannotInheritTheAgeOfTheOutgoingSong(double oldPosition, double age)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(oldPosition));
        time.At = age;
        clock.Update(time.Read(0, stamp: 0, length: 215) with { TrackTitle = "B" });
        Assert.AreEqual(0, clock.Position.TotalSeconds, .001);
        for (var i = 1; i <= 4; i++)
        {
            time.At = age + i;
            clock.Update(time.Read(i, length: 215) with { TrackTitle = "B" });
            Assert.AreEqual(i, clock.Position.TotalSeconds, .001);
        }
    }

    [TestMethod]
    [DataRow(280)]
    [DataRow(84)]
    public void AppleTitleFirstDiscardsTheOldCounterEvenIfItsStampOrPositionAdvances(int old)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var prior = time.Read(old);
        clock.Update(prior);
        time.At = .05;
        clock.Update(prior with { TrackTitle = "B", LastUpdated = time.GetUtcNow() });
        time.At = .20;
        clock.Update(time.Read(old) with { TrackTitle = "B" });
        Assert.AreEqual(.15, clock.Position.TotalSeconds, .001);
        time.At = 1.05;
        clock.Update(time.Read(old + 1, length: 213) with { TrackTitle = "B" });
        Assert.AreEqual(1, clock.Position.TotalSeconds, .001);
        time.At = 1.25;
        clock.Update(time.Read(0, stamp: 1.2, length: 213) with { TrackTitle = "B" });
        Assert.AreEqual(.05, clock.Position.TotalSeconds, .001);
        // The user can still seek or restart immediately.
        clock.Update(time.Read(94, length: 213) with { TrackTitle = "B" });
        Assert.AreEqual(94, clock.Position.TotalSeconds, .001);
        clock.Update(time.Read(0, length: 213) with { TrackTitle = "B" });
        Assert.AreEqual(0, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    [DataRow(4)]
    [DataRow(0)]
    public void AppleAlreadyRunningIncomingSongKeepsItsTimeWhenItsTitleFollows(int overlap)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(271));
        time.At = .1;
        var next = time.Read(overlap, length: 236);
        clock.Update(next);
        time.At = .43;
        clock.Update(next with { LastUpdated = time.GetUtcNow(), TrackTitle = "B" });
        Assert.AreEqual(overlap + .33, clock.Position.TotalSeconds, .001);
        time.At = .51;
        clock.Update(next with { LastUpdated = time.GetUtcNow(), TrackTitle = "B", AlbumTitle = "Album" });
        Assert.AreEqual(overlap + .41, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    public void AppleLateLengthCannotRestoreTheOutgoingPositionOrAStaleLead()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var a = time.Read(193);
        clock.Update(a);
        time.At = 4;
        clock.Update(time.Read(0, stamp: 2, length: 218) with { TrackTitle = "B" });
        time.At = 5;
        clock.Update(time.Read(1, length: 218) with { TrackTitle = "B" });
        Assert.AreEqual(1, clock.Position.TotalSeconds, .001);
        time.At = 5.1;
        clock.Update(a with { TrackTitle = "B", LastUpdated = time.GetUtcNow() });
        Assert.AreEqual(1.1, clock.Position.TotalSeconds, .001);
        time.At = 5.2;
        clock.Update(time.Read(72, length: 218) with { TrackTitle = "B" });
        Assert.AreEqual(72, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    [DataRow(Apple)]
    [DataRow(CloudMusic)]
    public void JoiningAtThirtyKeepsTheSameCueThroughDuplicateTicksAndSparseReports(string app)
    {
        var time = new Replay(app);
        var clock = new MediaPlaybackClock(time);
        var lyrics = LyricsParser.Parse("[00:30]first\n[00:31]second\n[00:38]third\n[00:39]fourth", LyricsProviderKind.LocalLrc);
        var timeline = new LyricsTimelineEngine();
        foreach (var t in new[] { 0, .25, .50, .75, 1, 2, 3, 8 })
        {
            time.At = t;
            if (t == 8) Assert.AreEqual(38, clock.Position.TotalSeconds, .0001);
            clock.Update(time.Read(30 + Math.Floor(t)));
            Assert.AreEqual(30 + t, clock.Position.TotalSeconds, .0001, $"at {t}s");
            var frame = timeline.GetFrame(lyrics, clock.Position, 0);
            Assert.AreEqual(t < 1 ? "first" : t < 8 ? "second" : "third", frame.Line?.Text);
        }
        time.At = 9;
        clock.Update(time.Read(12));
        Assert.AreEqual(12, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    [DataRow(Apple)]
    [DataRow(CloudMusic)]
    public void SparseWholeSecondsPreservePhaseButRealReverseAndRepeatRemainImmediate(string app)
    {
        var time = new Replay(app);
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(0));
        foreach (var t in new[] { 1.12, 3.22, 8.4, 13.55, 20.91, 22.07, 31.3, 275.88 })
        {
            time.At = t;
            clock.Update(time.Read(Math.Floor(t)));
            Assert.AreEqual(t, clock.Position.TotalSeconds, .0001, $"at {t}s");
        }
        clock.Update(time.Read(274));
        Assert.AreEqual(274, clock.Position.TotalSeconds, .0001);
        time.At += 8;
        clock.Update(time.Read(0));
        Assert.AreEqual(0, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void PauseResumeAndChangingDoNotCountIdleTimeOrLoseFraction()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(0));
        time.At = 1.4;
        clock.Update(time.Read(1, Paused));
        time.At += 18;
        Assert.AreEqual(1.4, clock.Position.TotalSeconds, .0001);
        clock.Update(time.Read(1, stamp: 1.4));
        time.At += 1.15;
        clock.Update(time.Read(2, Unknown));
        time.At += 5;
        clock.Update(time.Read(2));
        Assert.AreEqual(2.55, clock.Position.TotalSeconds, .0001);
        time.At += 1;
        clock.Update(time.Read(3));
        Assert.AreEqual(3.55, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void OldTimelineCannotUndoANewerSeekButFixedStampPublishersCanMove()
    {
        var time = new Replay(CloudMusic);
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(30));
        time.At = 1;
        clock.Update(time.Read(85));
        time.At = 1.25;
        clock.Update(time.Read(31, stamp: .75));
        Assert.AreEqual(85.25, clock.Position.TotalSeconds, .0001);
        time.At = 2;
        clock.Update(time.Read(12, stamp: 1));
        Assert.AreEqual(12, clock.Position.TotalSeconds, .0001);
        time.At = 332;
        clock.Update(time.Read(77, stamp: 1));
        Assert.AreEqual(77, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void UndatedPositionsCanMoveWithoutTurningEstimatesIntoSeekableTimelines()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var epoch = DateTimeOffset.FromFileTime(0);
        MediaSessionSnapshot Undated(double at)
        {
            var sample = time.Read(at);
            return sample with { Timeline = sample.Timeline with { LastUpdated = epoch } };
        }
        clock.Update(Undated(12));
        time.At = 1;
        clock.Update(Undated(78));
        Assert.AreEqual(78, clock.Position.TotalSeconds, .0001);
        Assert.IsTrue(clock.IsEstimated);
        time.At = 2;
        clock.Update(Undated(12));
        Assert.AreEqual(12, clock.Position.TotalSeconds, .0001);
        time.At = 2.25;
        clock.Update(Undated(0) with { Timeline = Undated(0).Timeline with { BoundsFromPreviousSnapshot = true } });
        Assert.AreEqual(12.25, clock.Position.TotalSeconds, .0001);
        time.At = 3;
        clock.Update(time.Read(26));
        Assert.AreEqual(26, clock.Position.TotalSeconds, .0001);
        Assert.IsFalse(clock.IsEstimated);
    }

    [TestMethod]
    public void NewTitleCannotBorrowTheLastNativeSampleOfThePreviousSong()
    {
        // Observed on Windows 26100. The metadata event won by one UI frame.
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var a = time.Read(14.05);
        clock.Update(a);
        time.At = .295;
        var b = time.Read(14.05, stamp: 0) with { TrackTitle = "B" };
        clock.Update(b);
        Assert.IsTrue(clock.IsEstimated);
        Assert.IsTrue(clock.Position.TotalSeconds < .001);
        time.At = .306;
        clock.Update(b with { AlbumTitle = "Album" });
        Assert.IsTrue(clock.Position.TotalSeconds < .02);
        time.At = .313;
        clock.Update(time.Read(0, stamp: .295) with { TrackTitle = "B", AlbumTitle = "Album" });
        Assert.IsFalse(clock.IsEstimated);
        Assert.AreEqual(.018, clock.Position.TotalSeconds, .0001);

        // Identical positions from a different session or an updated stamp
        // are observations in their own right. Do not force every song to zero.
        time.At = .4;
        clock.Update(time.Read(27) with { SessionId = "another" });
        time.At = .6;
        clock.Update(time.Read(27, stamp: .4) with { TrackTitle = "C" });
        Assert.AreEqual(27.2, clock.Position.TotalSeconds, .0001);
        clock.Update(time.Read(27) with { TrackTitle = "D" });
        Assert.AreEqual(27, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void ForwardReportJitterReconcilesWithoutReversingOrAccumulatingDelay()
    {
        var time = new Replay(CloudMusic);
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(6.9));
        time.At = 1.004;
        var shown = clock.Position;
        time.At = 1.008;
        clock.Update(time.Read(7.9));
        Assert.IsTrue(clock.Position >= shown);
        time.At += .005;
        var step = clock.Position;
        Assert.IsTrue(step > shown);
        clock.Update(time.Read(7.9));
        time.At += .25;
        Assert.AreEqual(8.155, clock.Position.TotalSeconds, .0001);

        var a = time.Read(14.05);
        clock.Update(a);
        time.At += .3;
        var b = a with { TrackTitle = "B", LastUpdated = time.GetUtcNow() };
        clock.Update(b);
        time.At += .025;
        shown = clock.Position;
        time.At += .015;
        clock.Update(time.Read(0) with { TrackTitle = "B" });
        Assert.IsTrue(clock.Position >= shown);
        time.At += .45;
        Assert.AreEqual(.45, clock.Position.TotalSeconds, .0001);
        clock.Update(time.Read(.45) with { TrackTitle = "B" });
        clock.Update(time.Read(.42) with { TrackTitle = "B" });
        Assert.AreEqual(.42, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void AcceptedDragSurvivesPriorTrajectoryAndOutOfOrderConfirmations()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var before = time.Read(0);
        clock.Update(before);
        clock.AcceptSeek(before, TimeSpan.FromSeconds(50), time.GetUtcNow());
        time.At = .1;
        clock.AcceptSeek(before, TimeSpan.FromSeconds(70), time.GetUtcNow());
        time.At = 1;
        clock.Update(time.Read(1));
        Assert.AreEqual(70.9, clock.Position.TotalSeconds, .0001);
        time.At = 1.1;
        clock.Update(time.Read(51));
        Assert.AreEqual(71, clock.Position.TotalSeconds, .0001);
        time.At = 1.2;
        clock.Update(time.Read(71.1));
        Assert.IsFalse(clock.IsAwaitingSeek);
        time.At = 1.3;
        clock.Update(time.Read(50, stamp: .9));
        Assert.AreEqual(71.2, clock.Position.TotalSeconds, .0001);
        clock.Update(time.Read(12));
        Assert.AreEqual(12, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    [DataRow(120, 4)]
    [DataRow(45, 120)]
    public void DelayedNativeConfirmationDoesNotRewindTheAcceptedWord(int target, int start)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var first = time.Read(start);
        clock.Update(first);
        clock.AcceptSeek(first, TimeSpan.FromSeconds(target), time.GetUtcNow());
        time.At = .14;
        var shown = clock.Position;
        time.At = .15;
        clock.Update(time.Read(target));
        Assert.IsFalse(clock.IsAwaitingSeek);
        Assert.IsTrue(clock.Position >= shown);
        time.At = .17;
        clock.Update(time.Read(target));
        Assert.IsTrue(clock.Position > shown);
        shown = clock.Position;
        time.At = .2;
        clock.Update(time.Read(target + .05));
        Assert.IsTrue(clock.Position > shown);
        time.At = .9;
        Assert.AreEqual(target + .75, clock.Position.TotalSeconds, .0001);
        clock.Update(time.Read(target - .2));
        Assert.AreEqual(target - .2, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void StalePausedReportDoesNotRevokeAcceptedSeekOrLeakItAcrossSessions()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var before = time.Read(10, Paused);
        clock.Update(before);
        clock.AcceptSeek(before, TimeSpan.FromSeconds(88), time.GetUtcNow());
        time.At = 10;
        clock.Update(time.Read(10, Paused));
        Assert.AreEqual(88, clock.Position.TotalSeconds, .0001);
        Assert.IsTrue(clock.IsSeekEstimate);
        clock.Update(time.Read(1) with { SessionId = "other" });
        Assert.IsFalse(clock.IsSeekEstimate);
        Assert.AreEqual(1, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void QueueDelayIsChargedOnceAtTheCorrectRate()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var start = time.Read(12.5, rate: 1.5);
        time.At = 1;
        clock.Update(start);
        Assert.AreEqual(14, clock.Position.TotalSeconds, .0001);
        var pause = time.Read(12.5, Paused, stamp: 0);
        time.At = 1.5;
        clock.Update(pause);
        Assert.AreEqual(14, clock.Position.TotalSeconds, .0001);
        time.At = 5;
        var resume = time.Read(12.5, rate: 2, stamp: 0);
        time.At = 5.75;
        clock.Update(resume);
        Assert.AreEqual(15.5, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void FractionalReportsAndLongGapsReanchorEvenWithinASecond()
    {
        var time = new Replay(CloudMusic);
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(12.25));
        time.At = 6;
        clock.Update(time.Read(18));
        Assert.AreEqual(18, clock.Position.TotalSeconds, .0001);
        time.At = 6.5;
        clock.Update(time.Read(18.12));
        Assert.AreEqual(18.12, clock.Position.TotalSeconds, .0001);
        time.At += 12;
        clock.Update(time.Read(21));
        Assert.AreEqual(21, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void MissingNativeTimelineWithRepeatedStampKeepsTheVisibleEstimate()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var empty = time.Read(0, length: 0);
        clock.Update(empty);
        for (var second = 1; second <= 20; second++)
        {
            time.At = second;
            Assert.AreEqual(second, clock.Position.TotalSeconds, .0001);
        }
        clock.Update(empty with { PlaybackState = Paused });
        time.At += 10;
        clock.Update(empty);
        Assert.AreEqual(20, clock.Position.TotalSeconds, .0001);
        clock.Update(time.Read(85));
        Assert.AreEqual(85, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void WaitingAndLineFramesAreReusedButTranslationsAndOverlappingVocalsChangeImmediately()
    {
        var engine = new LyricsTimelineEngine();
        var lead = new LyricsLine(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), "lead", null, []);
        var harmony = lead with { Text = "harmony", Start = TimeSpan.FromSeconds(13), End = TimeSpan.FromSeconds(15) };
        var doc = new LyricsDocument([lead, harmony], LyricsProviderKind.Amll);
        Assert.AreSame(engine.GetFrame(doc, TimeSpan.Zero, 0), engine.GetFrame(doc, TimeSpan.FromSeconds(9), 0));
        var first = engine.GetFrame(doc, TimeSpan.FromSeconds(10), 0);
        Assert.AreSame(first, engine.GetFrame(doc, TimeSpan.FromSeconds(11), 0));
        Assert.AreSame(harmony, engine.GetFrame(doc, TimeSpan.FromSeconds(14), 0).Line);
        Assert.AreSame(lead, engine.GetFrame(doc, TimeSpan.FromSeconds(15), 0).Line);
        var translated = lead with { Secondary = "translation" };
        Assert.AreSame(translated, engine.GetFrame(doc with { Lines = [translated, harmony] }, TimeSpan.FromSeconds(15), 0).Line);
    }

    [TestMethod]
    public void HiddenPlaybackAdvancesButSystemSleepDoesNotConsumeTheRestOfTheTrack()
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        var source = time.Read(30);
        clock.Update(source);
        time.At = 40.5;
        Assert.AreEqual(70.5, clock.Position.TotalSeconds, .0001);
        clock.SetSuspended(true);
        time.At += 3600;
        clock.SetSuspended(true);
        Assert.AreEqual(70.5, clock.Position.TotalSeconds, .0001);
        clock.SetSuspended(false);
        clock.SetSuspended(false);
        clock.Update(source);
        Assert.AreEqual(70.5, clock.Position.TotalSeconds, .0001);
        time.At += .25;
        Assert.AreEqual(70.75, clock.Position.TotalSeconds, .0001);
        clock.Update(time.Read(92.75));
        Assert.AreEqual(92.75, clock.Position.TotalSeconds, .0001);
    }

    [TestMethod]
    public void NonzeroMediaStartFileOffsetAndUserDelayEachApplyOnce()
    {
        var time = new Replay(CloudMusic);
        var clock = new MediaPlaybackClock(time);
        var session = time.Read(15, start: 12);
        clock.Update(session);
        var doc = LyricsParser.Parse("[offset:250]\n[00:03.00]<00:03.00>one<00:04.00>two\n[00:05.00]end", LyricsProviderKind.LocalLrc);
        var frame = new LyricsTimelineEngine().GetFrame(doc, clock.Position - session.Timeline.Start, 150);
        Assert.AreEqual(0, frame.WordIndex);
        Assert.AreEqual(.4, frame.WordProgress, .0001);
    }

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
    public void PublisherRestampingTheSameSecondCannotFlashTwoEarlierLinesOnCatchUp()
    {
        // Windows 26100, independent SMTC publisher. The last 12s refresh
        // was followed by a late 13, then 15 in the next 200 ms.
        var time = new Replay("HostedSession");
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(12));
        for (int i = 1; i <= 15; i++)
        {
            time.At = i * .2;
            clock.Update(time.Read(12));
        }
        time.At = 3.05;
        clock.Update(time.Read(12, stamp: 2.9));
        time.At = 3.2;
        clock.Update(time.Read(13));
        Assert.AreEqual(15.2, clock.Position.TotalSeconds, .001);
        time.At += .2;
        clock.Update(time.Read(15));
        Assert.AreEqual(15.4, clock.Position.TotalSeconds, .001);
        time.At += .1;
        clock.Update(time.Read(13));
        Assert.AreEqual(13, clock.Position.TotalSeconds, .001);

        // A precise publisher with no such pattern stays authoritative.
        time.At = 5;
        clock.Update(time.Read(20) with { SessionId = "another" });
        time.At += 3.2;
        clock.Update(time.Read(21) with { SessionId = "another" });
        Assert.AreEqual(21, clock.Position.TotalSeconds, .001);
    }

    [TestMethod]
    [DataRow(Apple)]
    [DataRow(CloudMusic)]
    public void AQueuedSampleFromBeforeSleepCannotConsumeTheSuspendedInterval(string app)
    {
        var time = new Replay(app);
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(30));
        time.At = 1;
        var queued = time.Read(31);
        time.At = 1.25;
        clock.SetSuspended(true);
        time.At += 120;
        clock.SetSuspended(false);
        time.At += .1;
        clock.Update(queued);
        Assert.AreEqual(31.35, clock.Position.TotalSeconds, .001);
        time.At += .65;
        clock.Update(time.Read(32));
        Assert.AreEqual(32, clock.Position.TotalSeconds, .001);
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
        Assert.IsTrue(clock.ResolveProvisionalSample());
        Assert.IsFalse(clock.HasProvisionalSample);
        Assert.AreEqual(.7, clock.Position.TotalSeconds, .001);
        time.At = 3.2;
        clock.Update(time.Read(1));
        Assert.AreEqual(1, clock.Position.TotalSeconds, .001);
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
    public void OnlyContinuousTimelineEventsCanReuseRecentMetadata()
    {
        var time = new Replay();
        var start = time.Read(3);
        time.At = .25;
        var sample = time.Read(3);
        Assert.IsTrue(sample.Timeline.IsProgressFrom(start.Timeline));
        Assert.IsTrue(time.Read(4).Timeline.IsProgressFrom(start.Timeline));
        Assert.IsTrue(start.HasSameTransport(sample));
        Assert.IsFalse(start.HasSameTransport(sample with { CanSeek = false }));
        Assert.IsFalse(start.HasSameTransport(time.Read(3, Paused)));
        foreach (var changed in new[]
        {
            time.Read(0).Timeline, time.Read(2).Timeline, time.Read(95).Timeline,
            time.Read(3, start: 1).Timeline, time.Read(3, length: 0).Timeline,
            time.Read(3, length: 192).Timeline, time.Read(3, rate: 1.5).Timeline,
            time.Read(3, stamp: -1).Timeline, sample.Timeline with { BoundsFromPreviousSnapshot = true },
        })
            Assert.IsFalse(changed.IsProgressFrom(start.Timeline), changed.ToString());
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
    public void AFullIntervalBetweenTheBadAndGoodSamplesCannotShiftTheRestOfTheSong()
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
            time.At = .2 + i + .8;
            clock.ResolveProvisionalSample();
            Assert.AreEqual(i + .8, clock.Position.TotalSeconds, .001);
            time.At += .1;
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
    [DataRow(true)]
    [DataRow(false)]
    public void PausingOrChangingRateDuringACorrectionDoesNotDropTheVisibleFraction(bool pause)
    {
        var time = new Replay();
        var clock = new MediaPlaybackClock(time);
        clock.Update(time.Read(30));
        time.At = 2.25;
        clock.Update(time.Read(31));
        time.At += 1;
        var tick = time.Read(32);
        clock.Update(tick);
        time.At += .15;
        var shown = clock.Position;
        clock.Update(tick with
        {
            PlaybackState = pause ? Paused : Playing,
            Timeline = tick.Timeline with { PlaybackRate = pause ? 1 : 1.5 },
            LastUpdated = time.GetUtcNow(),
        });
        Assert.AreEqual(shown, clock.Position);
        time.At += .5;
        if (pause) Assert.AreEqual(shown, clock.Position);
        else Assert.IsTrue(clock.Position > shown);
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
}
