using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using DropSpace.Core.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DropSpace.Core.Tests;

[TestClass]
public sealed class LyricsRecordingTests
{
    private static readonly LyricsQuery Lead = new("又是艷陽天", "郭靜", "陪著我的時候想著她", TimeSpan.FromSeconds(282));
    private const string Duet = "郭静; 韦礼安";
    private const string Release = "陪着我的时候想着她";

    [TestMethod]
    public void RestoredLyricsNeedTheExactRecordingAndCurrentUserChoices()
    {
        var saved = MediaSessionSnapshot.Empty with
        {
            SourceAppUserModelId = "Player", TrackTitle = Lead.Title, Artist = Lead.Artist, AlbumTitle = Lead.Album,
            SessionId = "old", PlaybackState = MediaPlaybackState.Playing, TrackNumber = 7,
            Timeline = new(TimeSpan.FromSeconds(80), TimeSpan.Zero, Lead.Duration, 1, DateTimeOffset.UtcNow),
        };
        var source = new LyricsDocument([new LyricsLine(TimeSpan.FromSeconds(5), Lead.Duration, "test", null, [])],
            LyricsProviderKind.LocalLrc).Bind(LyricsQuery.FromSession(saved), Lead.Title, Lead.Artist, Lead.Album, 0, 9);
        var settings = new AppSettings { Lyrics = new LyricsSettings { Enabled = true, Mode = LyricsMode.LocalLrc } };
        var resume = new LyricsResumePreview();
        var next = saved with { SessionId = "reconnected", Timeline = saved.Timeline with { Position = TimeSpan.FromSeconds(130) } };
        resume.Capture(saved, source, settings, 7);
        Assert.AreSame(source, resume.Take(next, settings, 7));
        Assert.IsNull(resume.Take(next, settings, 7));
        foreach (var changed in new[] { next with { Artist = "Other" }, next with { AlbumTitle = "Live" },
            next with { TrackTitle = "Re-recording" }, next with { SourceAppUserModelId = "Other" },
            next with { TrackNumber = 8 }, next with { PlaybackState = MediaPlaybackState.Stopped },
            next with { Timeline = saved.Timeline with { End = Lead.Duration.Add(TimeSpan.FromMilliseconds(1)) } },
            next with { Timeline = saved.Timeline with { BoundsFromPreviousSnapshot = true } } })
        {
            resume.Capture(saved, source, settings, 7);
            Assert.IsNull(resume.Take(changed, settings, 7));
            Assert.IsNull(resume.Take(next, settings, 7));
        }
        resume.Capture(saved, source, settings, 7);
        Assert.IsNull(resume.Take(next, settings with { Lyrics = settings.Lyrics with { LocalLrcDirectory = "Other" } }, 7));
        resume.Capture(saved, source, settings, 7);
        Assert.IsNull(resume.Take(next, settings, 8));
        resume.Capture(saved, source with { Lines = [source.Lines[0] with { TranslationOrigin = LyricsTranslationOrigin.LocalAi }] }, settings, 7);
        Assert.IsNull(resume.Take(next, settings, 7));
    }

    [TestMethod]
    public void CatalogueSpellingSurvivesSearchAdmissionAndCacheValidation()
    {
        var terms = LyricsMatcher.SearchTerms(Lead);
        Assert.AreEqual("又是艷陽天 郭靜", terms[0]);
        Assert.IsTrue(terms.Contains("又是艳阳天"));
        Assert.IsTrue(LyricsMatcher.SearchTerms(Lead with { Title = "又是艳阳天" }).Contains("又是艷陽天"));
        Assert.IsTrue(LyricsCandidateRules.SameReleaseTitle(Lead.Album, Release));
        var match = new LyricsMatchInfo("又是艳阳天", Duet, Release, 282.32, 9, "233846");
        Assert.AreEqual(9, LyricsMatcher.Score(Lead, match));
        Assert.IsTrue(LyricsMatcher.NeedsRecordingComparison(Lead, match));
        Assert.IsFalse(LyricsCandidateRules.HasAllRecordingEvidence(Lead, match));
        Assert.AreEqual(0, LyricsMatcher.Score(Lead with { Album = "" }, match));
        Assert.AreEqual(0, LyricsMatcher.Score(Lead, match with { DurationSeconds = 283.01 }));
        Assert.AreEqual(0, LyricsMatcher.Score(Lead, match with { Artist = "韦礼安; 郭静" }));
        Assert.AreEqual(0, LyricsMatcher.Score(Lead with { Artist = "郭靜; 韋禮安" }, match with { Artist = "郭静" }));
        Assert.IsTrue(LyricsMatcher.ConflictingCandidates(Lead, match, match with { Artist = "郭静; 另一位" }));
    }

    [TestMethod]
    public void CorrectTimedRecordingBeatsPlainDuplicateInBothOrders()
    {
        var plain = LyricsParser.Parse("plain only", LyricsProviderKind.Lrclib)
            .Bind(Lead, Lead.Title, Lead.Artist, Lead.Album, 282, 13, "plain");
        var timed = LyricsParser.Parse("[00:12.00]first\n[00:16.00]second", LyricsProviderKind.NetEase)
            .Bind(Lead, "又是艳阳天", Duet, Release, 282.32, 9, "timed");
        var full = timed.Bind(Lead, Lead.Title, Lead.Artist, Lead.Album, 282, 13, "full") with { Provider = LyricsProviderKind.Kugou };
        LyricsDocument Best(params LyricsDocument[] docs) => LyricsCandidateRules.Best(
            docs.Select(d => LyricsCandidateRules.Describe(d.Match!.CandidateId!, d, "")), Lead, LyricsProviderKind.Lrclib, null);
        Assert.AreSame(timed, Best(plain, timed));
        Assert.AreSame(timed, Best(timed, plain));
        Assert.AreSame(full, Best(timed, full, plain));
        Assert.AreSame(plain, Best(plain, timed with { Match = timed.Match! with { Album = "演唱會" } }));
    }

    [TestMethod]
    public void ScriptFoldingDoesNotEraseVersionsOrLexicalCharacters()
    {
        var query = new LyricsQuery("聽見你的聲音", "陳靜", "帶著夢", TimeSpan.FromSeconds(156));
        Assert.AreEqual(9, LyricsMatcher.Score(query, "听见你的声音", "陈静; 林明", "带着梦", 156));
        foreach (var version in new[] { " (Live 2020)", " (Remix)", " (Cover)", " (English Version)", " 现场版", " (伴奏)" })
            Assert.AreEqual(0, LyricsMatcher.Score(query, "听见你的声音" + version, "陈静", "带着梦", 156), version);
        Assert.IsFalse(LyricsMatcher.AreTitlesEquivalent("世界名著", "世界名着"));
        Assert.IsFalse(LyricsMatcher.AreTitlesEquivalent("他的著作", "他的着作"));
        Assert.IsFalse(LyricsMatcher.AreArtistCreditsCompatible("李著", "李着"));
        Assert.AreEqual(2, LyricsMatcher.SearchTerms(query with { Title = "夜に駆ける", Artist = "YOASOBI" }).Count);
    }

    [TestMethod]
    public void FullDisplayTitleRetainsTheQualifierMissingFromTheShortName()
    {
        foreach (var label in new[] { "Live", "Remix", "Explicit", "English Version", "feat. Singer", "现场版" })
        {
            var title = $"晴天 ({label})";
            Assert.AreEqual(title, LyricsMatcher.RecordingTitle("晴天", title));
            Assert.AreEqual(title, LyricsMatcher.RecordingTitle(title, "晴天"));
        }
        Assert.AreEqual("밤편지", LyricsMatcher.RecordingTitle("밤편지", "밤편지 (夜信)"));
    }

    [TestMethod]
    public void OnlyAppleRepeatedDisplayCreditCanRestoreAMissingAlbum()
    {
        var s = MediaSessionSnapshot.Empty with { TrackTitle = "Rolling in the Deep",
            SourceAppUserModelId = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App",
            Artist = "Adele — 21", AlbumArtist = "Adele — 21" };
        Assert.AreEqual("Adele", LyricsQuery.FromSession(s).Artist);
        Assert.AreEqual("21", LyricsQuery.FromSession(s).Album);
        Assert.AreEqual("", LyricsQuery.FromSession(s with { SourceAppUserModelId = "cloudmusic.exe" }).Album);
        Assert.AreEqual("", LyricsQuery.FromSession(s with { AlbumArtist = "Adele" }).Album);
        Assert.AreEqual("Live", LyricsQuery.FromSession(s with { AlbumTitle = "Live" }).Album);
    }
}
