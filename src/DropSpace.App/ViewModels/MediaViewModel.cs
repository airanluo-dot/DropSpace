using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Media;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using DropSpace.Core.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DropSpace.App.ViewModels;

public sealed class MediaViewModel : ObservableObject
{
    // The observer names are constant, including during high-rate playback.
    private static readonly PropertyChangingEventArgs PositionChanging = new(nameof(Position));
    private static readonly PropertyChangedEventArgs PositionChanged = new(nameof(Position));
    private static readonly PropertyChangedEventArgs PositionSecondsChanged = new(nameof(PositionSeconds));
    private static readonly PropertyChangedEventArgs LyricsChanged = new(nameof(Lyrics));
    private static readonly PropertyChangingEventArgs SpectrumChanging = new(nameof(Spectrum));
    private static readonly PropertyChangedEventArgs SpectrumChanged = new(nameof(Spectrum));
    private static readonly PropertyChangedEventArgs SpectrumBarsChanged = new(nameof(SpectrumBarLevels));

    private MediaSessionSnapshot _session = MediaSessionSnapshot.Empty;
    private LyricsHighlightFrame _lyrics = LyricsHighlightFrame.Empty;
    private LyricsDocument _lyricsDocument = LyricsDocument.Empty;
    // Metadata keys can recur after a skip. A UI action or lyric document
    // belongs to just one occurrence, including same-title duration changes.
    internal long TrackRevision { get; private set; }
    private long _lyricsTrackRevision = -1;
    private int _currentLyricIndex = -1;
    private static readonly LyricsPresentation NoPresentation = new(false, null, false, false);
    private LyricsPresentation _presentation = NoPresentation;
    private IReadOnlyList<LyricsLine>? _presentedLines;
    private TimeSpan _presentedPosition;
    private int _presentedDelay;
    private int _presentedIndex;
    private LyricsLine? _secondaryLine;
    private AppSettings? _secondarySettings;
    private string? _secondaryText;
    private LyricsQueryStatus _lyricsStatus = LyricsQueryStatus.Disabled;
    private readonly CapsuleSpectrumMotion _capsules = new();
    private long _spectrumTick;
    internal IReadOnlyList<double> SpectrumBarLevels => _capsules.Positions;
    internal bool SpectrumBarsMoving => _capsules.IsMoving;
    private SpectrumFrame _spectrum = SpectrumFrame.Empty;
    private string? _spectrumPresentationTrackIdentity;
    private ImageSource? _artwork;
    private Color? _artworkColor;
    private bool _highContrast;
    internal Color? IslandSpectrumColor =>
        Settings.IslandActivity.UseArtworkSpectrumColor && !_highContrast ? _artworkColor : null;
    internal void SetArtworkColor(Color? color) => SetProperty(ref _artworkColor, color, nameof(IslandSpectrumColor));
    internal void SetHighContrast(bool value) => SetProperty(ref _highContrast, value, nameof(IslandSpectrumColor));
    private TimeSpan _position;
    private (long Seconds, string? Text) _elapsed, _remaining;
    private (TimeSpan Position, int Delay, LyricsLine? Line, string? Text)? _preview;
    private AppSettings _settings = new();
    private AppUiMessage _controlError = AppUiMessage.Empty;
    private bool _isReducedMotion;
    private bool _positionEstimated = true;
    private bool _seekEstimate;
    private long _seekRequest;
    internal event Action<MediaSessionSnapshot, TimeSpan, DateTimeOffset, bool>? SeekAccepted;
    private string _notifiedCurrentLyricText = string.Empty;
    private string? _notifiedSecondaryLyricText;
    private string? _notifiedNextLyricText;
    private readonly IAppStringLocalizer _strings;
    private readonly HashSet<object> _visibleOwners = [];
    private readonly HashSet<object> _spectrumVisibleOwners = [];
    private bool _presentationVisible;
    private bool _spectrumPresentationVisible;
    // Only an actual island may request glow audio. Main-window Music presentation
    // visibility must not accidentally light an off-screen island or start its capture.
    private readonly HashSet<object> _islandGlowOwners = [];
    private bool _islandGlowActive;
    // The standalone music surface has its own audio owner. Closing or minimizing
    // it must not release the island's presentation or audio ownership.
    private readonly HashSet<object> _musicWindowAudioOwners = [];
    private bool _musicWindowAudioActive;
    public bool IsMusicWindowAudioActive => Volatile.Read(ref _musicWindowAudioActive);
    public void SetMusicWindowAudioActive(object owner, bool active)
    {
        var wasActive = IsMusicWindowAudioActive;
        if (active) _musicWindowAudioOwners.Add(owner); else _musicWindowAudioOwners.Remove(owner);
        Volatile.Write(ref _musicWindowAudioActive, _musicWindowAudioOwners.Count > 0);
        if (wasActive != IsMusicWindowAudioActive) OnPropertyChanged(nameof(IsMusicWindowAudioActive));
    }
    public bool IsIslandGlowActive => Volatile.Read(ref _islandGlowActive);
    public void SetIslandGlowActive(object owner, bool active)
    {
        var wasActive = IsIslandGlowActive;
        if (active) _islandGlowOwners.Add(owner); else _islandGlowOwners.Remove(owner);
        Volatile.Write(ref _islandGlowActive, _islandGlowOwners.Count > 0);
        if (wasActive != IsIslandGlowActive) OnPropertyChanged(nameof(IsIslandGlowActive));
    }
    public bool IsPresentationVisible => Volatile.Read(ref _presentationVisible);
    public bool IsSpectrumPresentationVisible => Volatile.Read(ref _spectrumPresentationVisible);
    public void SetPresentationVisible(object owner, bool visible, bool showSpectrum = true)
    {
        var wasVisible = IsPresentationVisible;
        var spectrumWasVisible = IsSpectrumPresentationVisible;
        if (visible) _visibleOwners.Add(owner); else _visibleOwners.Remove(owner);
        if (visible && showSpectrum) _spectrumVisibleOwners.Add(owner); else _spectrumVisibleOwners.Remove(owner);
        Volatile.Write(ref _presentationVisible, _visibleOwners.Count > 0);
        Volatile.Write(ref _spectrumPresentationVisible, _spectrumVisibleOwners.Count > 0);
        if (wasVisible != IsPresentationVisible) OnPropertyChanged(nameof(IsPresentationVisible));
        if (spectrumWasVisible != IsSpectrumPresentationVisible) OnPropertyChanged(nameof(IsSpectrumPresentationVisible));
    }
    public MediaViewModel(IMediaSessionService media, IAppStringLocalizer strings, ILogger<MediaViewModel> logger)
    {
        _strings = strings;
        PlayPauseCommand = new AsyncRelayCommand(token => Execute(() => media.PlayPauseAsync(token)), () => IsPlaying ? Session.CanPause : Session.CanPlay);
        PreviousCommand = new AsyncRelayCommand(token => Execute(() => media.SkipPreviousAsync(token)), () => Session.CanSkipPrevious);
        NextCommand = new AsyncRelayCommand(token => Execute(() => media.SkipNextAsync(token)), () => Session.CanSkipNext);
        SeekCommand = new AsyncRelayCommand<double?>(async value =>
        {
            if (!CanSeek || value is not { } seconds || !double.IsFinite(seconds)) return;
            var session = Session;
            var target = seconds >= session.Timeline.Duration.TotalSeconds ? session.Timeline.End :
                session.Timeline.Start + TimeSpan.FromSeconds(Math.Max(0, seconds));
            var sentAt = DateTimeOffset.UtcNow;
            var request = ++_seekRequest;
            var track = TrackRevision;
            bool IsCurrent() => request == _seekRequest;
            await Execute(async () =>
            {
                await media.SeekAsync(target, session);
                if (track == TrackRevision && session.IsSameTrack(Session))
                    SeekAccepted?.Invoke(session, target, sentAt, !IsCurrent());
            }, IsCurrent);
        }, _ => CanSeek, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        async Task Execute(Func<Task> action, Func<bool>? isCurrent = null)
        {
            var track = TrackRevision;
            var session = Session;
            try { ControlErrorMessage = AppUiMessage.Empty; await action(); }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                logger.LogDebug("Media control failed ({Category}).", exception.GetType().Name);
                if (track == TrackRevision && session.IsSameTrack(Session) && (isCurrent is null || isCurrent()))
                    ControlErrorMessage = AppUiMessage.Resource("MediaControlFailed");
            }
        }
    }
    internal bool CanSeek => Session.CanSeek && !PositionEstimated && Session.Timeline.Duration > TimeSpan.Zero;
    public string ControlError => _controlError.Render(_strings);
    private AppUiMessage ControlErrorMessage { set => SetProperty(ref _controlError, value, nameof(ControlError)); }
    public bool IsReducedMotion { get => _isReducedMotion; internal set => SetProperty(ref _isReducedMotion, value); }
    public bool PositionEstimated { get => _positionEstimated; internal set { if (SetProperty(ref _positionEstimated, value)) { OnPropertyChanged(nameof(TimelineStatus)); SeekCommand.NotifyCanExecuteChanged(); } } }
    public MediaSessionSnapshot Session
    {
        get => _session;
        internal set
        {
            var previous = _session;
            var previousTrack = previous.TrackIdentity;
            var currentTrack = value.TrackIdentity;
            var trackChanged = !previous.IsSameTrack(value);
            // Keep the latest snapshot for transport commands, without making
            // timestamp-only SMTC updates reapply fonts, controls and layout.
            if (!trackChanged && ReferenceEquals(previous.Artwork, value.Artwork) &&
                previous.SourceDisplayName == value.SourceDisplayName && previous.PlaybackState == value.PlaybackState &&
                previous.Timeline.Start == value.Timeline.Start && previous.Timeline.End == value.Timeline.End &&
                previous.CanSeek == value.CanSeek && previous.CanPlay == value.CanPlay && previous.CanPause == value.CanPause &&
                previous.CanSkipNext == value.CanSkipNext && previous.CanSkipPrevious == value.CanSkipPrevious)
            {
                _session = value;
                return;
            }
            var couldSeek = CanSeek;
            var hadSpectrumPresentation = HasSpectrumPresentationFor(previousTrack);
            if (trackChanged) TrackRevision++;
            if (!SetProperty(ref _session, value)) return;
            if (trackChanged)
            {
                ControlErrorMessage = AppUiMessage.Empty;
                _spectrumPresentationTrackIdentity = null;
                _capsules.Reset();
                _spectrumTick = 0;
                SetProperty(ref _currentLyricIndex, -1, nameof(CurrentLyricIndex));
                OnPropertyChanged(nameof(LyricsLines));
            }
            var titleChanged = previous.TrackTitle != value.TrackTitle;
            var artistChanged = previous.Artist != value.Artist;
            var playbackChanged = (previous.PlaybackState == MediaPlaybackState.Playing) != IsPlaying;
            var startChanged = previous.Timeline.Start != value.Timeline.Start;
            if (titleChanged) OnPropertyChanged(nameof(Title));
            if (artistChanged) OnPropertyChanged(nameof(Artist));
            // Position and observation timestamps belong to the clock. They cannot
            // invalidate the same track's title, lyric text or control capabilities.
            if (trackChanged || startChanged) NotifyLyricTextChanges();
            if (previous.SourceDisplayName != value.SourceDisplayName) OnPropertyChanged(nameof(SourceDisplayName));
            if (playbackChanged)
            {
                OnPropertyChanged(nameof(IsPlaying)); OnPropertyChanged(nameof(PlaybackSymbol)); OnPropertyChanged(nameof(PlayPauseLabel));
            }
            if (previous.Timeline.Duration != value.Timeline.Duration) OnPropertyChanged(nameof(DurationSeconds));
            if (hadSpectrumPresentation != HasSpectrumPresentationFor(currentTrack)) OnPropertyChanged(nameof(HasSpectrumPresentation));
            if (startChanged)
            {
                OnPropertyChanged(PositionSecondsChanged); OnPropertyChanged(nameof(ElapsedText));
            }
            if (startChanged || previous.Timeline.End != value.Timeline.End)
                OnPropertyChanged(nameof(RemainingText));
            if (artistChanged || previous.AlbumTitle != value.AlbumTitle) OnPropertyChanged(nameof(ArtistAlbum));
            if (titleChanged)
            {
                OnPropertyChanged(nameof(TimelineStatus)); OnPropertyChanged(nameof(LyricsStatusText));
            }
            if (playbackChanged || previous.CanPlay != value.CanPlay || previous.CanPause != value.CanPause)
                PlayPauseCommand.NotifyCanExecuteChanged();
            if (previous.CanSkipPrevious != value.CanSkipPrevious) PreviousCommand.NotifyCanExecuteChanged();
            if (previous.CanSkipNext != value.CanSkipNext) NextCommand.NotifyCanExecuteChanged();
            if (couldSeek != CanSeek) SeekCommand.NotifyCanExecuteChanged();
        }
    }
    public LyricsHighlightFrame Lyrics
    {
        get => _lyrics;
        internal set => SetLyricFrame(value, -1);
    }

    internal void SetLyricFrame(LyricsHighlightFrame value, int lineIndex)
    {
        // Word progress still notifies renderers. Text only depends on the
        // selected row and the clock, which publishes its own changes.
        if (_currentLyricIndex == lineIndex && ReferenceEquals(_lyrics.Line, value.Line))
        {
            if (_lyrics == value) return;
            _lyrics = value;
            OnPropertyChanged(LyricsChanged);
            return;
        }

        // Identical text and intervals can belong to different singers. The
        // timeline knows the exact occurrence, even for two otherwise equal rows.
        var lines = LyricsLines;
        var index = lineIndex >= 0 && lineIndex < lines.Count && ReferenceEquals(lines[lineIndex], value.Line)
            ? lineIndex : FindLyricIndex(value.Line);
        if (_currentLyricIndex == index && _lyrics == value) return;
        _lyrics = value;
        SetProperty(ref _currentLyricIndex, index, nameof(CurrentLyricIndex));
        // Observers of the frame can now read its corresponding row index immediately.
        OnPropertyChanged(LyricsChanged);
        NotifyLyricTextChanges();
    }

    public IReadOnlyList<LyricsLine> LyricsLines =>
        _lyricsTrackRevision == TrackRevision ? _lyricsDocument.Lines : [];
    public int CurrentLyricIndex => _currentLyricIndex;

    internal TimeSpan LyricSeekDuration => CanSeek && Settings.Lyrics.Enabled && _lyricsTrackRevision == TrackRevision &&
        _lyricsDocument.HasSynchronizedTiming ? Session.Timeline.Duration : TimeSpan.Zero;

    internal bool CanReportMissingTranslation(string target) =>
        LyricsStatus == LyricsQueryStatus.Found && _lyricsTrackRevision == TrackRevision &&
        LyricsLanguagePolicy.IsAdmissionCurrent(_lyricsDocument, target) &&
        _lyricsDocument.TranslationAdmission!.Decision is LyricsWholeTrackDecision.AllowAi or LyricsWholeTrackDecision.ProviderTarget;

    internal void SetLyricsDocument(LyricsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (ReferenceEquals(_lyricsDocument, document) &&
            _lyricsTrackRevision == TrackRevision) return;
        _lyricsDocument = document;
        _preview = null;
        _presentedLines = null;
        _presentation = NoPresentation;
        _lyricsTrackRevision = TrackRevision;
        var index = FindLyricIndex(_lyrics.Line);
        var rowChanged = _currentLyricIndex != index;
        _currentLyricIndex = index;
        OnPropertyChanged(nameof(LyricsLines));
        if (rowChanged) OnPropertyChanged(nameof(CurrentLyricIndex));
        OnPropertyChanged(nameof(LyricsStatusText));
        NotifyLyricTextChanges();
    }
    public LyricsQueryStatus LyricsStatus
    {
        get => _lyricsStatus;
        internal set
        {
            if (!SetProperty(ref _lyricsStatus, value)) return;
            NotifyLyricTextChanges(); OnPropertyChanged(nameof(LyricsStatusText));
        }
    }
    public SpectrumFrame Spectrum
    {
        get => _spectrum;
        internal set
        {
            var trackIdentity = Session.TrackIdentity;
            var hadSpectrumPresentation = HasSpectrumPresentationFor(trackIdentity);
            if (IsPlaying && value.CaptureMode == AudioCaptureMode.ProcessLoopback)
                _spectrumPresentationTrackIdentity = trackIdentity;
            if (_spectrum != value)
            {
                OnPropertyChanging(SpectrumChanging);
                _spectrum = value;
                OnPropertyChanged(SpectrumChanged);
            }
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var elapsed = _spectrumTick == 0 ? 1d / 60 : System.Diagnostics.Stopwatch.GetElapsedTime(_spectrumTick, now).TotalSeconds;
            _spectrumTick = now;
            if (HasSpectrumPresentationFor(trackIdentity) && Settings.IslandActivity.ShowSpectrum &&
                _capsules.Advance(value.Bands, IsPlaying, IsReducedMotion, elapsed))
                OnPropertyChanged(SpectrumBarsChanged);
            if (hadSpectrumPresentation != HasSpectrumPresentationFor(trackIdentity)) OnPropertyChanged(nameof(HasSpectrumPresentation));
        }
    }
    // Once established for this track, keep the meter through pause and capture
    // recovery. Empty/unavailable frames supply zero targets until real PCM returns.
    public bool HasSpectrumPresentation => HasSpectrumPresentationFor(Session.TrackIdentity);
    private bool HasSpectrumPresentationFor(string trackIdentity) => Session.IsActive &&
        string.Equals(_spectrumPresentationTrackIdentity, trackIdentity, StringComparison.Ordinal);
    public ImageSource? Artwork { get => _artwork; internal set => SetProperty(ref _artwork, value); }
    public AppSettings Settings
    {
        get => _settings;
        internal set
        {
            var languageChanged = _settings.Language != value.Language;
            if (!SetProperty(ref _settings, value)) return;
            NotifyLyricTextChanges(); OnPropertyChanged(nameof(LyricsStatusText)); OnPropertyChanged(nameof(TimelineStatus));
            if (languageChanged) OnPropertyChanged(string.Empty);
        }
    }
    public TimeSpan Position
    {
        get => _position;
        internal set
        {
            if (_position == value) return;
            var oldElapsed = (long)PositionSeconds;
            OnPropertyChanging(PositionChanging);
            _position = value;
            OnPropertyChanged(PositionChanged);
            OnPropertyChanged(PositionSecondsChanged);
            if (oldElapsed != (long)PositionSeconds)
            {
                OnPropertyChanged(nameof(ElapsedText));
                if (Session.Timeline.Duration > TimeSpan.Zero) OnPropertyChanged(nameof(RemainingText));
            }
            NotifyLyricTextChanges();
        }
    }
    public string Title => Session.TrackTitle;
    public string Artist => Session.Artist;
    public string SourceDisplayName => Session.SourceDisplayName;
    public string ArtistAlbum => JoinMetadata(Artist, Session.AlbumTitle);
    internal static string JoinMetadata(string first, string second) =>
        string.IsNullOrWhiteSpace(second) ? string.IsNullOrWhiteSpace(first) ? string.Empty : first :
        string.IsNullOrWhiteSpace(first) ? second : string.Concat(first, " · ", second);
    public string PlayPauseLabel => _strings.Get(IsPlaying ? "MediaPauseLabel" : "MediaPlayLabel");
    internal bool SeekEstimate { get => _seekEstimate; set { if (SetProperty(ref _seekEstimate, value)) OnPropertyChanged(nameof(TimelineStatus)); } }
    public string TimelineStatus => string.IsNullOrEmpty(Title) ? string.Empty : PositionEstimated || SeekEstimate ? _strings.Get("MediaEstimatedTimeline") : string.Empty;
    public LyricsPresentation LyricPresentation
    {
        get
        {
            var lines = LyricsLines;
            if (lines.Count == 0) return NoPresentation;
            var index = CurrentLyricIndex;
            var active = index >= 0 && index < lines.Count ? lines[index] : null;
            var position = Position - Session.Timeline.Start;
            var delay = Settings.Lyrics.DelayMilliseconds;
            // Word progress does not change an active row. Waiting and
            // interlude cues, however, advance with the clock even in a gap.
            if (ReferenceEquals(lines, _presentedLines) && index == _presentedIndex &&
                (active is not null || (position == _presentedPosition && delay == _presentedDelay)))
                return _presentation;

            // Progressive translation can replace the row before the next
            // highlight frame. Always read from the current document.
            var frame = active is null ? LyricsHighlightFrame.Empty :
                ReferenceEquals(Lyrics.Line, active) ? Lyrics : Lyrics with { Line = active };
            _presentation = LyricsDisplayPolicy.Presentation(lines, frame, position, delay, index, _presentation);
            _presentedLines = lines;
            _presentedPosition = position;
            _presentedDelay = delay;
            _presentedIndex = index;
            return _presentation;
        }
    }
    public string CurrentLyricText => Settings.Lyrics.Enabled && LyricPresentation is { HasLyrics: true } presentation
        ? presentation.Line?.Text ?? string.Empty : Title;
    public string? SecondaryLyricText
    {
        get
        {
            var line = LyricPresentation.Line;
            var settings = Settings;
            if (ReferenceEquals(line, _secondaryLine) && ReferenceEquals(settings, _secondarySettings))
                return _secondaryText;
            _secondaryText = LyricsDisplayPolicy.SecondaryPresentation(line,
                LyricsTranslationTargetPolicy.ToLanguageTag(settings.LyricsTranslationTarget),
                settings.Lyrics.Enabled && settings.Lyrics.SecondaryLyrics, settings.Lyrics.ShowAiLyricsLabel);
            _secondaryLine = line;
            _secondarySettings = settings;
            return _secondaryText;
        }
    }
    public string? NextLyricText
    {
        get
        {
            if (!Settings.Lyrics.Enabled || _lyricsTrackRevision != TrackRevision) return null;
            // The clock may move before the new highlight frame arrives during a seek.
            // Only reuse the preview for the same document, clock and anchor line.
            var position = Position - Session.Timeline.Start;
            var delay = Settings.Lyrics.DelayMilliseconds;
            if (_preview is { } preview && preview.Position == position && preview.Delay == delay &&
                ReferenceEquals(preview.Line, Lyrics.Line)) return preview.Text;
            var text = LyricsPreviewPolicy.NextLine(_lyricsDocument.Lines, Lyrics, position, delay)?.Text;
            _preview = (position, delay, Lyrics.Line, text);
            return text;
        }
    }
    public string NextLyricLabel => _strings.Get("MediaNextLyricLabel");
    public string CurrentLyricsLabel => _strings.Get("MusicLyricsSection");
    public string LyricsStatusText => string.IsNullOrEmpty(Title) || !Settings.Lyrics.Enabled ? string.Empty : LyricsStatus switch
    {
        LyricsQueryStatus.Loading => _strings.Get("LyricsLoading"),
        LyricsQueryStatus.NotFound => _strings.Get("LyricsNotFound"),
        LyricsQueryStatus.Ambiguous => _strings.Get("LyricsAmbiguous"),
        LyricsQueryStatus.Failed => _strings.Get("LyricsFailed"),
        LyricsQueryStatus.Found when _lyricsDocument.BodyQuality == LyricsBodyQuality.ConfirmedInstrumental => _strings.Get("LyricsInstrumental"),
        LyricsQueryStatus.Found when LyricsLines.Count > 0 && !_lyricsDocument.HasSynchronizedTiming => _strings.Get("LyricsUnsynced"),
        _ => string.Empty,
    };
    public bool IsPlaying => Session.PlaybackState == MediaPlaybackState.Playing;
    public string PlaybackSymbol => IsPlaying ? "pause.fill" : "play.fill";
    public double PositionSeconds => Math.Max(0, (Position - Session.Timeline.Start).TotalSeconds);
    public double ProgressSliderSeconds => Math.Min(PositionSeconds, Session.Timeline.Duration.TotalSeconds);
    public double DurationSeconds => Math.Max(1, Session.Timeline.Duration.TotalSeconds);
    public string ElapsedText => FormatTime((long)PositionSeconds, ref _elapsed);
    public string RemainingText => Session.Timeline.Duration > TimeSpan.Zero
        ? FormatTime(RemainingSeconds(Session.Timeline.Duration.TotalSeconds, PositionSeconds), ref _remaining, "-") : "—";

    // Both ends of the slider must add up to the displayed duration.
    // Truncating the two fractional intervals independently loses a second.
    internal static long RemainingSeconds(double duration, double elapsed) =>
        Math.Max(0, (long)duration - (long)Math.Max(0, elapsed));
    public IAsyncRelayCommand PlayPauseCommand { get; }
    public IAsyncRelayCommand PreviousCommand { get; }
    public IAsyncRelayCommand NextCommand { get; }
    public IAsyncRelayCommand<double?> SeekCommand { get; }

    private int FindLyricIndex(LyricsLine? line)
    {
        if (line is null) return -1;
        // A translation can replace the line object. Prefer an exact reference
        // anywhere in the current track before falling back to a matching original.
        var lines = LyricsLines;
        var fallback = -1;
        if (_currentLyricIndex >= 0 && _currentLyricIndex < lines.Count)
        {
            var current = lines[_currentLyricIndex];
            if (ReferenceEquals(current, line)) return _currentLyricIndex;
            if (SameOriginal(current, line)) fallback = _currentLyricIndex;
        }
        for (var index = 0; index < lines.Count; index++)
        {
            var candidate = lines[index];
            if (ReferenceEquals(candidate, line)) return index;
            if (fallback < 0 && SameOriginal(candidate, line)) fallback = index;
        }
        return fallback;
    }

    // The view model raises a separate content notification when a frame
    // changes the visible text, selected line, spectrum availability or status.
    internal static bool IsFrameChange(string? name) => name is nameof(Position)
        or nameof(PositionSeconds) or nameof(ElapsedText)
        or nameof(RemainingText) or nameof(Spectrum)
        or nameof(SpectrumBarLevels) or nameof(Lyrics);

    private void NotifyLyricTextChanges()
    {
        SetProperty(ref _notifiedCurrentLyricText, CurrentLyricText, nameof(CurrentLyricText));
        SetProperty(ref _notifiedSecondaryLyricText, SecondaryLyricText, nameof(SecondaryLyricText));
        SetProperty(ref _notifiedNextLyricText, NextLyricText, nameof(NextLyricText));
    }

    private static bool SameOriginal(LyricsLine left, LyricsLine right) =>
        left.Start == right.Start && left.End == right.End && left.IsBackground == right.IsBackground && left.Text == right.Text;
    private static string FormatTime(long seconds, ref (long Seconds, string? Text) last, string prefix = "")
    {
        if (last.Seconds != seconds || last.Text is null)
            last = (seconds, FormatSeconds(seconds, prefix));
        return last.Text;
    }

    internal static string FormatSeconds(long seconds, string prefix = "") => seconds >= 3600
        ? $"{prefix}{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
        : $"{prefix}{seconds / 60}:{seconds % 60:00}";
}
