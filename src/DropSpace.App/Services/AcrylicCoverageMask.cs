using DropSpace.Core.Overlay;
using System.Numerics;
using Wuc = Windows.UI.Composition;

namespace DropSpace.App.Services;

/// <summary>The physical mask and the point the host holds still during a morph.</summary>
internal readonly record struct AcrylicFrame(OverlayRegionSignature Region, float PixelsPerDip, Vector2 Anchor)
{
    internal static AcrylicFrame Create(OverlayFrameGeometry geometry, OverlayFrameAnchor? slot)
    {
        var x = slot is { Centered: false } dock ? (dock.FromRight ? 1f : 0f) : 0.5f;
        var y = slot is { FromBottom: true } ? 1f : 0f;
        return new(geometry.Region, (float)(geometry.DpiScale * geometry.SurfaceScale), new Vector2(x, y));
    }
}

/// <summary>Geometry-only physical pixel coverage over the controller's actual Acrylic brush.</summary>
internal sealed class AcrylicCoverageMask : IDisposable
{
    private readonly Wuc.Compositor _compositor;
    private readonly Wuc.ShapeVisual _visual = null!;
    private readonly Wuc.CompositionVisualSurface _surface = null!;
    private readonly Wuc.CompositionSurfaceBrush _surfaceBrush = null!;
    private readonly Wuc.CompositionMaskBrush _mask = null!;
    private readonly List<IDisposable> _owned = [];
    private readonly Dictionary<byte, Wuc.CompositionColorBrush> _fills = [];
    private readonly CornerPair _top = null!, _bottom = null!;
    private readonly Wuc.CompositionRectangleGeometry _header = null!, _body = null!, _footer = null!;
    private (int Width, int Height, int Top, int Bottom)? _geometry;
    private (float PixelsPerDip, Vector2 Anchor)? _projection;
    private bool _disposed;
    private int _updates, _cacheHits;

    // Four mirrored quarters share two sets of local geometries. Edges depend
    // only on radius. Resizing the body translates groups and three solid
    // spans, never every antialiasing pixel.
    private readonly record struct Run(int X, int Y, int Width, byte Alpha);
    private sealed record Quarter(List<Run> Runs, int Transparent, int Partial);
    private sealed record CornerPair(Wuc.CompositionContainerShape Left, Wuc.CompositionContainerShape Right)
    {
        internal List<CornerSlot> Slots { get; } = [];
        internal Quarter? Applied { get; set; }
    }
    private sealed record CornerSlot(Wuc.CompositionRectangleGeometry Geometry, Wuc.CompositionSpriteShape Left,
        Wuc.CompositionSpriteShape Right)
    {
        internal Run Applied { get; set; }
    }

    private byte[]? _diagnosticCoverage;
    internal Wuc.CompositionMaskBrush Brush => _mask;
    internal Wuc.Compositor Compositor => _compositor;
    internal Wuc.CompositionVisualSurface CoverageSurface => _surface;
    // The compositor consumes the rectangles directly. Only an explicit
    // diagnostic read needs a pixel array, and only for the current geometry.
    internal byte[] Coverage
    {
        get
        {
            if (_geometry is not { } shape) return [];
            if (_diagnosticCoverage is not null) return _diagnosticCoverage;
            var pixels = new byte[checked(shape.Width * shape.Height)];
            var w = shape.Width;
            var h = shape.Height;
            for (var y = 0; y < h; y++)
            {
                var inset = y < shape.Top ? shape.Top : y >= h - shape.Bottom ? shape.Bottom : 0;
                pixels.AsSpan(y * w + inset, w - inset * 2).Fill(255);
            }
            void Write(Quarter quarter, bool bottom)
            {
                foreach (var run in quarter.Runs)
                {
                    var row = (bottom ? h - run.Y - 1 : run.Y) * w;
                    pixels.AsSpan(row + run.X, run.Width).Fill(run.Alpha);
                    pixels.AsSpan(row + w - run.X - run.Width, run.Width).Fill(run.Alpha);
                }
            }
            Write(_top.Applied!, false);
            Write(_bottom.Applied!, true);
            return _diagnosticCoverage = pixels;
        }
    }

    internal AcrylicCoverageMask(Wuc.Compositor compositor)
    {
        _compositor = compositor;
        try
        {
            _visual = Own(compositor.CreateShapeVisual());
            _header = CreateSolid();
            _body = CreateSolid();
            _footer = CreateSolid();
            _top = new(CreateCorner(1, 1), CreateCorner(-1, 1));
            _bottom = new(CreateCorner(1, -1), CreateCorner(-1, -1));
            _surface = Own(compositor.CreateVisualSurface());
            _surface.SourceVisual = _visual;
            _surfaceBrush = Own(compositor.CreateSurfaceBrush(_surface));
            _surfaceBrush.Stretch = Wuc.CompositionStretch.None;
            _surfaceBrush.BitmapInterpolationMode = Wuc.CompositionBitmapInterpolationMode.NearestNeighbor;
            _mask = Own(compositor.CreateMaskBrush());
            _mask.Mask = _surfaceBrush;
        }
        catch { try { Dispose(); } catch { } throw; }
    }

    private T Own<T>(T resource) where T : IDisposable { _owned.Add(resource); return resource; }
    internal void SetSource(Wuc.CompositionBrush? source) => _mask.Source = source;

    internal void UpdateGeometry(AcrylicFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (region, pixelsPerDip, anchor) = frame;
        // The backdrop can still have the previous XAML extent when this mask
        // arrives. Filling that extent would stretch the corners and briefly
        // restore an older width during contraction. Align before scaling so a
        // source coordinate x lands at x / p + anchor * (hostSize - maskSize / p).
        // Both sizes keep their own units: host DIPs and physical mask pixels.
        var projection = (pixelsPerDip, anchor);
        if (_projection != projection)
        {
            _surfaceBrush.HorizontalAlignmentRatio = anchor.X;
            _surfaceBrush.VerticalAlignmentRatio = anchor.Y;
            _surfaceBrush.AnchorPoint = anchor * (1 - pixelsPerDip);
            _surfaceBrush.Scale = new Vector2(1 / pixelsPerDip);
            _projection = projection;
        }
        var width = region.WidthPixels;
        var height = region.HeightPixels;
        var topRadius = region.TopRadiusPixels;
        var bottomRadius = region.BottomRadiusPixels;
        var maximumRadius = Math.Min(width, height) / 2;
        if (width <= 0 || height <= 0 || topRadius < 0 || bottomRadius < 0 || topRadius > maximumRadius || bottomRadius > maximumRadius)
            throw new ArgumentOutOfRangeException(nameof(topRadius));
        var key = (width, height, topRadius, bottomRadius);
        if (_geometry == key) return;
        var previous = _geometry;
        _geometry = null;
        _diagnosticCoverage = null;
        var top = GetQuarter(topRadius);
        var bottom = bottomRadius == topRadius ? top : GetQuarter(bottomRadius);
        ApplyQuarter(_top, top);
        ApplyQuarter(_bottom, bottom);
        if (previous?.Width != width) _top.Right.Offset = new Vector2(width, 0);
        if (previous?.Height != height) _bottom.Left.Offset = new Vector2(0, height);
        if (previous?.Width != width || previous?.Height != height)
        {
            _bottom.Right.Offset = new Vector2(width, height);
            _visual.Size = new Vector2(width, height);
            _surface.SourceSize = new Vector2(width, height);
        }
        if (previous?.Top != topRadius)
        {
            _header.Offset = new Vector2(topRadius, 0);
            _body.Offset = new Vector2(0, topRadius);
        }
        if (previous?.Bottom != bottomRadius || previous?.Height != height)
            _footer.Offset = new Vector2(bottomRadius, height - bottomRadius);
        if (previous?.Width != width || previous?.Top != topRadius)
            _header.Size = new Vector2(width - topRadius * 2, topRadius);
        if (previous?.Width != width || previous?.Bottom != bottomRadius)
            _footer.Size = new Vector2(width - bottomRadius * 2, bottomRadius);
        _body.Size = new Vector2(width, height - topRadius - bottomRadius);
        _geometry = key;
        _updates++;
    }

    private Wuc.CompositionRectangleGeometry CreateSolid()
    {
        var geometry = Own(_compositor.CreateRectangleGeometry());
        var shape = Own(_compositor.CreateSpriteShape(geometry));
        shape.FillBrush = GetFill(255);
        _visual.Shapes.Add(shape);
        return geometry;
    }

    private Wuc.CompositionContainerShape CreateCorner(int x, int y)
    {
        var corner = Own(_compositor.CreateContainerShape());
        corner.Scale = new Vector2(x, y);
        _visual.Shapes.Add(corner);
        return corner;
    }

    private void ApplyQuarter(CornerPair pair, Quarter quarter)
    {
        if (ReferenceEquals(pair.Applied, quarter)) { _cacheHits++; return; }
        pair.Applied = null;
        for (var i = 0; i < quarter.Runs.Count; i++)
        {
            if (i == pair.Slots.Count)
            {
                var geometry = Own(_compositor.CreateRectangleGeometry());
                var left = Own(_compositor.CreateSpriteShape(geometry));
                var right = Own(_compositor.CreateSpriteShape(geometry));
                pair.Left.Shapes.Add(left);
                pair.Right.Shapes.Add(right);
                pair.Slots.Add(new(geometry, left, right));
            }
            var slot = pair.Slots[i];
            var run = quarter.Runs[i];
            if (slot.Applied == run) continue;
            if (slot.Applied.X != run.X || slot.Applied.Y != run.Y)
                slot.Geometry.Offset = new Vector2(run.X, run.Y);
            if (slot.Applied.Width != run.Width)
                slot.Geometry.Size = new Vector2(run.Width, 1);
            if (slot.Applied.Alpha != run.Alpha)
                slot.Left.FillBrush = slot.Right.FillBrush = GetFill(run.Alpha);
            slot.Applied = run;
        }
        for (var i = quarter.Runs.Count; i < pair.Slots.Count; i++)
        {
            var slot = pair.Slots[i];
            if (slot.Applied.Width == 0) break;
            slot.Geometry.Size = Vector2.Zero;
            slot.Applied = slot.Applied with { Width = 0 };
        }
        pair.Applied = quarter;
    }

    private static byte Alpha8(int covered)
    {
        var scaled = 255 * covered;
        var quotient = scaled / 4096;
        var remainder = scaled % 4096;
        if (remainder > 2048 || remainder == 2048 && (quotient & 1) != 0) quotient++;
        return (byte)quotient;
    }

    // Exact count of the original 64x64 midpoint lattice; no RGB or area approximation.
    private static Quarter BuildQuarter(int radius)
    {
        var runs = new List<Run>(3 * radius);
        var transparent = 0;
        var partial = 0;
        var difference = new int[radius + 1];
        var scaledRadius = (long)radius * 128;
        var squaredRadius = checked(scaledRadius * scaledRadius);
        // Walk outward from the circle center: horizontal odd reach only decreases.
        // Across the entire quarter, the loop decreases reach fewer than 64*r times.
        var oddReach = scaledRadius - 1;
        for (var y = radius - 1; y >= 0; y--)
        {
            Array.Clear(difference);
            var nearestY = (long)(radius - y - 1) * 128;
            for (var subRow = 0; subRow < 64; subRow++)
            {
                var distanceY = nearestY + 2 * subRow + 1;
                var squaredReach = squaredRadius - distanceY * distanceY;
                while (oddReach * oddReach > squaredReach) oddReach -= 2;
                // Positive odd coordinates 1,3,...reach are exactly the midpoint samples.
                var sampleColumns = (int)((oddReach + 1) / 2);
                var fullPixels = sampleColumns / 64;
                var remainder = sampleColumns % 64;
                difference[0] += 64;
                difference[fullPixels] -= 64;
                if (remainder != 0)
                {
                    difference[fullPixels] += remainder;
                    difference[fullPixels + 1] -= remainder;
                }
            }
            var firstOpaque = radius;
            var covered = 0;
            for (var fromCenter = 0; fromCenter < radius; fromCenter++)
            {
                covered += difference[fromCenter];
                var x = radius - fromCenter - 1;
                var alpha = Alpha8(covered);
                if (alpha == 255) firstOpaque = x;
                else if (alpha == 0) transparent++;
                else { runs.Add(new Run(x, y, 1, alpha)); partial++; }
            }
            if (firstOpaque < radius)
                runs.Add(new Run(firstOpaque, y, radius - firstOpaque, 255));
        }
        return new Quarter(runs, transparent, partial);
    }

    private Wuc.CompositionColorBrush GetFill(byte alpha)
    {
        if (!_fills.TryGetValue(alpha, out var fill))
        {
            fill = Own(_compositor.CreateColorBrush(Microsoft.UI.ColorHelper.FromArgb(alpha, 255, 255, 255)));
            _fills.Add(alpha, fill);
        }
        return fill;
    }

    private readonly Dictionary<int, Quarter> _quarters = [];
    private readonly Queue<int> _quarterOrder = [];
    private Quarter GetQuarter(int radius)
    {
        if (!_quarters.TryGetValue(radius, out var quarter))
        {
            quarter = BuildQuarter(radius);
            if (_quarters.Count >= 64) _quarters.Remove(_quarterOrder.Dequeue());
            _quarters.Add(radius, quarter); _quarterOrder.Enqueue(radius);
        }
        return quarter;
    }
    private object? CaptureProjection()
    {
        if (_geometry is not { } size || _projection is not { } projection) return null;
        // The 569 px mask was briefly painted into the previous 612 px host.
        // Check the installed brush at both extents. A same-size destination
        // alone cannot distinguish a registered surface from a stretched one.
        var source = new Vector2(size.Width, size.Height);
        var ratio = projection.PixelsPerDip;
        var alignment = new Vector2(_surfaceBrush.HorizontalAlignmentRatio, _surfaceBrush.VerticalAlignmentRatio);
        var scale = _surfaceBrush.Scale;
        var pivot = _surfaceBrush.AnchorPoint;
        var offset = _surfaceBrush.Offset;
        var center = _surfaceBrush.CenterPoint;
        float Error(Vector2 delta)
        {
            var target = (source + delta) / ratio;
            var aligned = alignment * (target - source) - pivot * target;
            var first = ((aligned - center) * scale + center + offset) * ratio;
            var last = first + source * scale * ratio;
            var desired = projection.Anchor * delta;
            return Math.Max(Vector2.Distance(first, desired), Vector2.Distance(last, desired + source));
        }
        var error = Math.Max(Error(Vector2.Zero), Error(new Vector2(43, 33)));
        var stretch = _surfaceBrush.Stretch;
        return new
        {
            passed = stretch == Wuc.CompositionStretch.None && error < 1f / 64,
            pixelsPerDip = ratio, stretch = stretch.ToString(), maxErrorPixels = error
        };
    }

    internal object Snapshot()
    {
        var top = _top.Applied;
        var bottom = _bottom.Applied;
        return new
        {
            physicalGeometry = _geometry is { } g ? new { g.Width, g.Height, TopRadius = g.Top, BottomRadius = g.Bottom } : null,
            projection = CaptureProjection(),
            geometryUpdates = _updates, cacheHits = _cacheHits,
            cachedPlans = _quarters.Count, shapeCount = 3 + 2 * (_top.Slots.Count + _bottom.Slots.Count), colorBrushCount = _fills.Count,
            sourceType = _mask.Source?.GetType().FullName, sourceIsMask = _mask.Source is Wuc.CompositionMaskBrush,
            transparentPixels = 2 * ((top?.Transparent ?? 0) + (bottom?.Transparent ?? 0)),
            partialPixels = 2 * ((top?.Partial ?? 0) + (bottom?.Partial ?? 0)),
            alphaOnly = true, interpolation = _surfaceBrush.BitmapInterpolationMode.ToString()
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var errors = new List<Exception>();
        // The owner detaches the target first; no framework-owned source or compositor is closed.
        for (var index = _owned.Count - 1; index >= 0; index--)
            try { _owned[index].Dispose(); } catch (Exception error) { errors.Add(error); }
        _owned.Clear(); _fills.Clear(); _quarters.Clear(); _quarterOrder.Clear();
        _top?.Slots.Clear(); _bottom?.Slots.Clear();
        _geometry = null; _diagnosticCoverage = null;
        if (errors.Count != 0) throw new AggregateException("Acrylic coverage cleanup failed.", errors);
    }
}
