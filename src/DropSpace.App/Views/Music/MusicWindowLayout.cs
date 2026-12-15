using Windows.Foundation;

namespace DropSpace.App.Views.Music;

/// <summary>Presentation geometry only. No media, timers, sessions or settings ownership.</summary>
internal readonly record struct MusicWindowFrame(Rect Cover, Rect Metadata, Rect Controls, Rect Lyrics,
    Rect Translation, Rect Footer, double LyricsOpacity, double ControlsOpacity,
    double TitleSize, double ArtistSize, double CoverRadius, double PlaybackMix, double CoverScale)
{
    internal const double TransitionSeconds = .48;

    private static double Smooth(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private bool IsHeader => Metadata.Left >= Cover.Right && Metadata.Top < Cover.Bottom + 8;

    // Title and artwork cross the same corner in opposite directions.
    // Move along the bottom edge to the dock, then lift the title alongside
    // the thumbnail. The return trip first makes room for the growing cover.
    // Every returned rectangle is a displayed pose, including interruptions.
    private static (Rect Cover, Rect Title) RouteArtwork(in MusicWindowFrame from,
        in MusicWindowFrame to, double t, Rect cover, Rect title, bool retargeted)
    {
        if (from.IsHeader == to.IsHeader) return (cover, title);
        static Rect Lerp(Rect a, Rect b, double u) => new(
            a.X + (b.X - a.X) * u, a.Y + (b.Y - a.Y) * u,
            a.Width + (b.Width - a.Width) * u, a.Height + (b.Height - a.Height) * u);
        var entering = to.IsHeader;
        var dock = entering ? to : from;
        var corner = dock.Metadata;
        corner.Y = dock.Cover.Bottom + 8;
        if (entering)
        {
            var distance = Math.Abs(from.Cover.Width - dock.Cover.Width) + Math.Abs(from.Metadata.X - corner.X);
            var split = .67 * Math.Sqrt(Math.Min(1, distance / 220));
            if (t >= split)
                return (dock.Cover, Lerp(corner, dock.Metadata, Smooth((t - split) / (1 - split))));
            var u = t / split;
            var travel = retargeted ? Smooth(u) : 1 - (1 - u) * (1 - u) * (1 + .16 * u);
            return (Lerp(from.Cover, dock.Cover, travel), Lerp(from.Metadata, corner, travel));
        }

        var clearance = Math.Clamp((corner.Y - dock.Metadata.Y) / (dock.Cover.Height + 8), 0, 1);
        var release = .17 * Math.Sqrt(clearance);
        if (t < release)
            return (dock.Cover, Lerp(dock.Metadata, corner, Smooth(t / release)));
        var v = (t - release) / (1 - release);
        var rest = 1 - v;
        var expansion = 1 - rest * rest * rest * rest * (1 + 4 * v);
        return (Lerp(dock.Cover, to.Cover, expansion), Lerp(corner, to.Metadata, expansion));
    }

    // Reveal the reading column from the top in portrait and from the left
    // in split view. A passing title must never hide an entire horizontal
    // strip of lyrics when just its right edge overlaps the column.
    internal Rect? LyricsClip
    {
        get
        {
            if (LyricsOpacity <= 0) return null;
            var title = Metadata;
            var overlapX = Math.Max(Cover.Right, title.Right) + 7 - Lyrics.X;
            var overlapY = Math.Max(Cover.Bottom, title.Bottom) + 7 - Lyrics.Y;
            if (overlapX <= 0 || overlapY <= 0) return null;
            var horizontal = Math.Max(0, Lyrics.X - Math.Min(Cover.X, title.X));
            var vertical = Math.Max(0, Lyrics.Y - Math.Min(Cover.Y, title.Y));
            var turn = (horizontal - vertical) / Math.Max(1, horizontal + vertical);
            var left = Math.Min(Lyrics.Width, overlapX * Smooth(1 + turn));
            var top = Math.Min(Lyrics.Height, overlapY * Smooth(1 - turn));
            return new Rect(left, top, Math.Max(0, Lyrics.Width - left), Math.Max(0, Lyrics.Height - top));
        }
    }

    internal static MusicWindowFrame Interpolate(in MusicWindowFrame from, in MusicWindowFrame to, double t,
        MusicWindowFrame? previous, double velocityScale)
    {
        // A fresh input takes effect on the first frame. During an interruption
        // the curve starts with the incoming velocity, then decays to rest.
        var tail = 1 - t;
        var square = tail * tail;
        var decay = square * square * tail;
        var progress = 1 - decay * (1 + (previous is null ? 1.75 : 5) * t);
        var carry = velocityScale * t * decay;
        var prior = previous ?? from;
        double Mix(double a, double b, double old)
        {
            // Suppress stale perpendicular motion after an orientation change.
            // A reversal may coast at most a few DIPs before following the new target.
            var delta = b - a;
            var position = a + delta * progress;
            if (carry == 0 || old == a || delta == 0) return position;
            var bound = Math.Min(5, Math.Abs(delta) * .04);
            var tangent = (a - old) * carry;
            return position + tangent * bound / Math.Sqrt(bound * bound + tangent * tangent);
        }
        Rect Place(Rect a, Rect b, Rect old) => new(
            Mix(a.X, b.X, old.X), Mix(a.Y, b.Y, old.Y),
            Math.Max(1, Mix(a.Width, b.Width, old.Width)), Math.Max(1, Mix(a.Height, b.Height, old.Height)));

        // Only a fully hidden pane waits for the cover. An interrupted fade
        // must respond immediately and cannot collapse a still-visible row.
        var entering = from.LyricsOpacity < to.LyricsOpacity;
        var lead = entering && from.LyricsOpacity == 0 ? .48 : 0;
        var fade = Math.Clamp((progress - lead) / (entering ? 1 - lead : .84), 0, 1);
        var lyricOpacity = from.LyricsOpacity + (to.LyricsOpacity - from.LyricsOpacity) * fade * fade * (3 - 2 * fade);
        // Lay out newly revealed text at its final line width while it is still
        // transparent. Never rewrap an outgoing lyric on its way off screen.
        var lyrics = from.LyricsOpacity == 0 ? to.Lyrics : to.LyricsOpacity == 0 ? from.Lyrics :
            Place(from.Lyrics, to.Lyrics, prior.Lyrics);
        var (cover, title) = RouteArtwork(from, to, t, Place(from.Cover, to.Cover, prior.Cover),
            Place(from.Metadata, to.Metadata, prior.Metadata), previous is not null);
        return new(cover, title,
            Place(from.Controls, to.Controls, prior.Controls), lyrics,
            Place(from.Translation, to.Translation, prior.Translation), Place(from.Footer, to.Footer, prior.Footer),
            lyricOpacity, Math.Clamp(Mix(from.ControlsOpacity, to.ControlsOpacity, prior.ControlsOpacity), 0, 1),
            Mix(from.TitleSize, to.TitleSize, prior.TitleSize), Mix(from.ArtistSize, to.ArtistSize, prior.ArtistSize),
            Mix(from.CoverRadius, to.CoverRadius, prior.CoverRadius),
            Math.Clamp(Mix(from.PlaybackMix, to.PlaybackMix, prior.PlaybackMix), 0, 1),
            Mix(from.CoverScale, to.CoverScale, prior.CoverScale));
    }
}

internal static class MusicWindowLayout
{
    internal const double ActionSize = 44;
    internal const double StatusHeight = 20;
    internal const double SeekHeight = 48;
    internal const double PlaybackHeight = 58;
    internal const double VolumeHeight = 40;
    internal const double MinimumBodyWidth = 320;
    internal const double MinimumBodyHeight = 360;

    internal static bool IsPortrait(double width, double height) => width < 660 || width < height * 1.22;

    internal static MusicWindowFrame Create(double width, double height, bool portrait,
        bool lyrics, bool controls, bool playing, bool hasStatus)
    {
        // On ultrawide displays keep the player and the lyrics within reading distance.
        var spread = portrait ? width : Math.Min(width, height * 2.5);
        var inset = Math.Clamp(Math.Min(spread, height) * .048, 16, 64);
        var left = (width - spread) / 2 + inset;
        var inner = spread - 2 * inset;
        var gap = Math.Clamp(height * .022, 8, 24);
        var titleSize = Math.Clamp(height * .036, 20, 28);
        var artistSize = Math.Clamp(height * .025, 15, 19);
        var metadataHeight = Math.Ceiling((titleSize + artistSize) * 1.4 + 3);

        // The three spacer rows share this space 1:1:2. The four control rows keep
        // their native hit targets even when the user flattens the window.
        var spacerHeight = Math.Clamp((height - 400) * .08, 12, 32);
        var actionsTop = SeekHeight + PlaybackHeight + VolumeHeight + spacerHeight;
        var actionBottom = actionsTop + ActionSize;
        var controlsHeight = actionBottom + StatusHeight;
        var visibleHeight = hasStatus ? controlsHeight : actionBottom;
        var bottomY = height - inset - visibleHeight;

        Rect cover, metadata, transport, lyricBounds;
        if (portrait && lyrics)
        {
            var side = Math.Clamp(inner * .16, 48, 76);
            var textGap = Math.Clamp(inset * .6, 12, 22);
            titleSize = 21;
            artistSize = 16;
            const double headerTextHeight = 55;
            var headerHeight = Math.Max(side, headerTextHeight);
            cover = new(left, inset + (headerHeight - side) / 2, side, side);
            metadata = new(cover.Right + textGap, inset + (headerHeight - headerTextHeight) / 2,
                inner - side - textGap, headerTextHeight);
            var lyricsY = inset + headerHeight + gap;
            var lyricsBottom = controls ? bottomY - gap : height - inset;
            lyricBounds = new(left, lyricsY, inner, lyricsBottom - lyricsY);
            transport = new(left, controls ? bottomY : height + gap, inner, controlsHeight);
        }
        else
        {
            var split = !portrait && lyrics;
            var columnWidth = split ? spread * .40 : Math.Min(inner, height * .78);
            var columnX = split ? left : (width - columnWidth) / 2;
            var artworkRoom = bottomY - metadataHeight - 2 * gap - inset;
            var side = Math.Min(columnWidth, artworkRoom);
            // In split view the controls stay anchored while the artwork can grow
            // vertically. Without lyrics the complete player is centered as one unit.
            var extra = artworkRoom - side;
            var coverY = inset + extra / 2;
            var metadataY = split || portrait ? inset + artworkRoom + gap : coverY + side + gap;
            cover = new(columnX + (columnWidth - side) / 2, coverY, side, side);
            metadata = new(columnX, metadataY, columnWidth, metadataHeight);
            transport = new(columnX, metadata.Bottom + gap, columnWidth, controlsHeight);

            var lyricsX = portrait ? left : left + spread * .40 + Math.Clamp(spread * .035, 24, 72);
            lyricBounds = new(lyricsX, inset, left + inner - lyricsX, height - 2 * inset);
        }

        var footer = new Rect(transport.X + transport.Width * .25 - ActionSize / 2, transport.Y + actionsTop, ActionSize, ActionSize);
        var translation = new Rect(transport.X + transport.Width * .75 - ActionSize / 2, transport.Y + actionsTop, ActionSize, ActionSize);
        return new(cover, metadata, transport, lyricBounds, translation, footer,
            lyrics ? 1 : 0, controls ? 1 : 0, titleSize, artistSize,
            portrait && lyrics ? 9 : 12, playing ? 1 : 0, portrait && lyrics || playing ? 1 : .74);
    }
}
