using System.Numerics;
using Wuc = Windows.UI.Composition;

namespace DropSpace.App.Services;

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
    private readonly List<MaskSlot> _rectangles = [];
    private readonly Dictionary<(int Width, int Height, int Top, int Bottom), MaskPlan> _plans = [];
    private readonly Queue<(int, int, int, int)> _planOrder = [];
    private (int Width, int Height, int Top, int Bottom)? _geometry;
    private bool _disposed;
    private int _updates, _cacheHits;

    private readonly record struct MaskRectangle(int X, int Y, int Span, int Height, byte Alpha);
    private sealed class MaskSlot(Wuc.CompositionRectangleGeometry geometry, Wuc.CompositionSpriteShape shape)
    {
        internal Wuc.CompositionRectangleGeometry Geometry { get; } = geometry;
        internal Wuc.CompositionSpriteShape Shape { get; } = shape;
        internal int X, Y, Span, Height;
        internal byte Alpha;
        internal bool HasOffset, HasSize, HasFill;
    }
    private readonly record struct EdgePixel(int X, byte Alpha);
    private readonly record struct Scanline(int FirstOpaque, int Start, int End);
    private sealed record Quarter(Scanline[] Rows, List<EdgePixel> Edges, int Transparent);
    private sealed record MaskPlan(List<MaskRectangle> Rectangles, int Transparent, int Partial);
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
            foreach (var rectangle in _plans[shape].Rectangles)
            {
                for (var y = rectangle.Y; y < rectangle.Y + rectangle.Height; y++)
                    pixels.AsSpan(y * shape.Width + rectangle.X, rectangle.Span).Fill(rectangle.Alpha);
            }
            return _diagnosticCoverage = pixels;
        }
    }

    internal AcrylicCoverageMask(Wuc.Compositor compositor)
    {
        _compositor = compositor;
        try
        {
            _visual = Own(compositor.CreateShapeVisual());
            _surface = Own(compositor.CreateVisualSurface());
            _surface.SourceVisual = _visual;
            _surfaceBrush = Own(compositor.CreateSurfaceBrush(_surface));
            _surfaceBrush.Stretch = Wuc.CompositionStretch.Fill;
            _surfaceBrush.BitmapInterpolationMode = Wuc.CompositionBitmapInterpolationMode.NearestNeighbor;
            _mask = Own(compositor.CreateMaskBrush());
            _mask.Mask = _surfaceBrush;
        }
        catch { try { Dispose(); } catch { } throw; }
    }

    private T Own<T>(T resource) where T : IDisposable { _owned.Add(resource); return resource; }
    internal void SetSource(Wuc.CompositionBrush? source) => _mask.Source = source;

    internal void UpdateGeometry(int width, int height, int topRadius, int bottomRadius)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var maximumRadius = Math.Min(width, height) / 2;
        if (width <= 0 || height <= 0 || topRadius < 0 || bottomRadius < 0 || topRadius > maximumRadius || bottomRadius > maximumRadius)
            throw new ArgumentOutOfRangeException(nameof(topRadius));
        var key = (width, height, topRadius, bottomRadius);
        if (_geometry == key) return;
        if (!_plans.TryGetValue(key, out var plan))
        {
            plan = BuildPlan(width, height, topRadius, bottomRadius);
            if (_plans.Count >= 64) _plans.Remove(_planOrder.Dequeue());
            _plans.Add(key, plan); _planOrder.Enqueue(key);
        }
        else _cacheHits++;
        // A partially failed application must not leave the prior geometry eligible for a no-op.
        var resize = _geometry is not { } previous || previous.Width != width || previous.Height != height;
        _geometry = null;
        _diagnosticCoverage = null;
        for (var index = 0; index < plan.Rectangles.Count; index++)
        {
            var rectangle = plan.Rectangles[index];
            if (index == _rectangles.Count)
            {
                var geometry = Own(_compositor.CreateRectangleGeometry());
                var shape = Own(_compositor.CreateSpriteShape(geometry));
                _visual.Shapes.Add(shape); _rectangles.Add(new MaskSlot(geometry, shape));
            }
            var item = _rectangles[index];
            if (!item.HasOffset || item.X != rectangle.X || item.Y != rectangle.Y)
            {
                item.Geometry.Offset = new Vector2(rectangle.X, rectangle.Y);
                item.X = rectangle.X; item.Y = rectangle.Y; item.HasOffset = true;
            }
            if (!item.HasSize || item.Span != rectangle.Span || item.Height != rectangle.Height)
            {
                item.Geometry.Size = new Vector2(rectangle.Span, rectangle.Height);
                item.Span = rectangle.Span; item.Height = rectangle.Height; item.HasSize = true;
            }
            if (!item.HasFill || item.Alpha != rectangle.Alpha)
            {
                item.Shape.FillBrush = GetFill(rectangle.Alpha);
                item.Alpha = rectangle.Alpha; item.HasFill = true;
            }
        }
        for (var index = plan.Rectangles.Count; index < _rectangles.Count; index++)
        {
            var item = _rectangles[index];
            if (item.HasSize && (item.Span != 0 || item.Height != 0))
            {
                item.Geometry.Size = Vector2.Zero;
                item.Span = 0; item.Height = 0;
            }
        }
        if (resize)
        {
            _visual.Size = new Vector2(width, height);
            _surface.SourceSize = new Vector2(width, height);
        }
        _geometry = key; _updates++;
    }

    private MaskPlan BuildPlan(int width, int height, int topRadius, int bottomRadius)
    {
        _ = checked(width * height);
        var top = GetQuarter(topRadius);
        var bottom = bottomRadius == topRadius ? top : GetQuarter(bottomRadius);
        var partial = 2 * (top.Edges.Count + bottom.Edges.Count);
        var rectangles = new List<MaskRectangle>(partial + topRadius + bottomRadius + 1);
        for (var y = 0; y < topRadius; y++) AddScanline(rectangles, top, y, y, width);
        var middleHeight = height - topRadius - bottomRadius;
        if (middleHeight > 0) rectangles.Add(new MaskRectangle(0, topRadius, width, middleHeight, 255));
        for (var y = height - bottomRadius; y < height; y++)
            AddScanline(rectangles, bottom, height - y - 1, y, width);
        return new MaskPlan(rectangles, 2 * (top.Transparent + bottom.Transparent), partial);
    }

    private static void AddScanline(List<MaskRectangle> rectangles, Quarter quarter, int row, int y, int width)
    {
        var line = quarter.Rows[row];
        // The lattice walks from the center out. Reverse the left side to
        // preserve the compositor's left-to-right slot order, then mirror.
        for (var i = line.End - 1; i >= line.Start; i--)
        {
            var edge = quarter.Edges[i];
            rectangles.Add(new MaskRectangle(edge.X, y, 1, 1, edge.Alpha));
        }
        if (width > line.FirstOpaque * 2)
            rectangles.Add(new MaskRectangle(line.FirstOpaque, y, width - line.FirstOpaque * 2, 1, 255));
        for (var i = line.Start; i < line.End; i++)
        {
            var edge = quarter.Edges[i];
            rectangles.Add(new MaskRectangle(width - edge.X - 1, y, 1, 1, edge.Alpha));
        }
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
        if (radius == 0) return new Quarter([], [], 0);
        var rows = new Scanline[radius];
        var edges = new List<EdgePixel>(2 * radius);
        var transparent = 0;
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
            var start = edges.Count;
            var firstOpaque = radius;
            var covered = 0;
            for (var fromCenter = 0; fromCenter < radius; fromCenter++)
            {
                covered += difference[fromCenter];
                var x = radius - fromCenter - 1;
                var alpha = Alpha8(covered);
                if (alpha == 255) firstOpaque = x;
                else if (alpha == 0) transparent++;
                else edges.Add(new EdgePixel(x, alpha));
            }
            rows[y] = new Scanline(firstOpaque, start, edges.Count);
        }
        return new Quarter(rows, edges, transparent);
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
    internal object Snapshot()
    {
        var plan = _geometry is { } key ? _plans[key] : null;
        return new
        {
            physicalGeometry = _geometry is { } g ? new { g.Width, g.Height, TopRadius = g.Top, BottomRadius = g.Bottom } : null,
            geometryUpdates = _updates, cacheHits = _cacheHits,
            cachedPlans = _plans.Count, shapeCount = _rectangles.Count, colorBrushCount = _fills.Count,
            sourceType = _mask.Source?.GetType().FullName, sourceIsMask = _mask.Source is Wuc.CompositionMaskBrush,
            transparentPixels = plan?.Transparent ?? 0, partialPixels = plan?.Partial ?? 0,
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
        _owned.Clear(); _fills.Clear(); _rectangles.Clear(); _plans.Clear(); _planOrder.Clear(); _quarters.Clear(); _quarterOrder.Clear();
        _geometry = null; _diagnosticCoverage = null;
        if (errors.Count != 0) throw new AggregateException("Acrylic coverage cleanup failed.", errors);
    }
}
