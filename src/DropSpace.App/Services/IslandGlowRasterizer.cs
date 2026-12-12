using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using DropSpace.Core.Overlay;

namespace DropSpace.App.Services;

/// <summary>
/// A bounded, premultiplied BGRA halo with a small overlap under the island. The signed distance uses the island's
/// unchanged rounded contour; only the light outside it drifts. No bitmap background
/// or shape displacement is used, and every outermost pixel is completely transparent.
/// </summary>
internal sealed class IslandGlowRasterizer
{
    internal const double PaddingDips = OverlayPlacementPolicy.DynamicIslandTopGapDips;
    internal const double InnerOverlapDips = 3;
    private const int AroundSteps = 512;
    private const int DistanceSteps = 160;
    private const int GaussianStepsPerUnit = 256;
    private static readonly double[] GaussianSamples = CreateGaussianSamples();
    private static readonly DistanceProfile[] DistanceProfiles = CreateDistanceProfiles();
    private readonly record struct DistanceProfile(double Distance, double Coverage, double BaseLight, double CoreLight);
    private readonly record struct Sample(int Pixel, int Lookup, int SimplifiedLookup, float SimplifiedCoverage);
    private readonly record struct Projection(double SourceY, double Coverage, double Lateral, int Around);
    private Projection[] _projection = [];
    private readonly List<Sample> _samples = [];
    private readonly int[] _lookup = new int[AroundSteps * DistanceSteps];
    // A compact edge samples only a fraction of the distance profile. Track
    // those exact bins for each perimeter position, including the projected
    // glow during transitions. The lookup itself remains shared across shapes.
    private const int MaskWords = (DistanceSteps + 63) / 64;
    private readonly ulong[] _fullBins = new ulong[AroundSteps * MaskWords];
    private readonly ulong[] _projectedBins = new ulong[AroundSteps * MaskWords];
    private readonly ulong[] _computedBins = new ulong[AroundSteps * MaskWords];
    private readonly double[] _frameBands = new double[6];
    private readonly double _scale;
    private (int Width, int Height, int TopRadius, int BottomRadius) _shape;
    private TaskbarEdge _edge;
    private bool _geometryDirty;
    private double _lastPhase;
    private double _lastBrightness;
    private double _lastSimplification;
    private bool _hasRenderedFrame;

    public IslandGlowRasterizer(int surfaceWidth, int surfaceHeight, int topRadius, int bottomRadius, double scale,
        TaskbarEdge edge = TaskbarEdge.Top)
    {
        if (!double.IsFinite(scale) || scale <= 0) throw new ArgumentOutOfRangeException(nameof(scale));
        _scale = scale;
        PaddingPixels = checked((int)Math.Ceiling(PaddingDips * scale));
        SetGeometry(surfaceWidth, surfaceHeight, topRadius, bottomRadius, edge);
    }

    // An Island spring changes its physical contour every display frame. Retain
    // the bounded working storage instead of putting several large arrays on the
    // LOH on each frame (and collecting them while the UI is animating).
    public void SetGeometry(int surfaceWidth, int surfaceHeight, int topRadius, int bottomRadius, TaskbarEdge edge = TaskbarEdge.Top)
    {
        if (surfaceWidth <= 0 || surfaceHeight <= 0) throw new ArgumentOutOfRangeException(nameof(surfaceWidth));
        topRadius = Math.Clamp(topRadius, 0, Math.Min(surfaceWidth, surfaceHeight) / 2);
        bottomRadius = Math.Clamp(bottomRadius, 0, Math.Min(surfaceWidth, surfaceHeight) / 2);
        var shape = (surfaceWidth, surfaceHeight, topRadius, bottomRadius);
        if (_shape == shape && _edge == edge) return;
        _edge = edge;
        _shape = shape;
        // Clear the previous extent, including pixels outside a newly smaller
        // contour. Capacity is not the active bitmap extent; native upload uses
        // PixelCount exclusively.
        var oldPixelCount = PixelCount;
        Width = checked(surfaceWidth + 2 * PaddingPixels);
        Height = checked(surfaceHeight + 2 * PaddingPixels);
        var pixelCount = PixelCount;
        if (Pixels.Length < pixelCount)
            Pixels = new int[checked((pixelCount + 131_071) / 131_072 * 131_072)];
        else
            Array.Clear(Pixels, 0, oldPixelCount);
        _samples.Clear();
        Array.Clear(_fullBins);
        Array.Clear(_projectedBins);
        _geometryDirty = true;
        var scale = _scale;
        var halfWidth = surfaceWidth / 2d;
        var halfHeight = surfaceHeight / 2d;
        var bottomQuarter = HalfContourLength(halfWidth, halfHeight, bottomRadius);
        var topQuarter = HalfContourLength(halfWidth, halfHeight, topRadius);
        var perimeter = 2 * (bottomQuarter + topQuarter);
        var vertical = edge is TaskbarEdge.Left or TaskbarEdge.Right;
        BuildProjection(vertical, halfWidth, halfHeight, bottomQuarter, topQuarter, perimeter);
        for (var y = 1; y < Height - 1; y++)
        {
            var dy = y + 0.5 - PaddingPixels - halfHeight;
            var radius = dy < 0 ? topRadius : bottomRadius;
            var rowOutward = edge == TaskbarEdge.Bottom ? -dy : dy;
            var qy = Math.Abs(dy) - halfHeight + radius;
            // The central rectangle is guaranteed deeper than the finite inner
            // overlap. Skip it without evaluating a distance/arc for every fully
            // transparent body pixel, especially at high DPI in expanded mode.
            var interiorInset = Math.Max(radius, InnerOverlapDips * scale);
            var interiorLeft = (int)Math.Ceiling(PaddingPixels + interiorInset - .5);
            var skipInterior = Math.Abs(dy) <= halfHeight - InnerOverlapDips * scale;
            // Left and right share distance and corner angle. Keep the actual
            // perimeter position and the taskbar projection separate.
            var last = (Width - 1) / 2;
            if (skipInterior) last = Math.Min(last, interiorLeft - 1);
            for (var x = 1; x <= last; x++)
            {
                var dx = x + 0.5 - PaddingPixels - halfWidth;
                var qx = Math.Abs(dx) - halfWidth + radius;
                // Only a corner needs a Euclidean distance. On either
                // straight the signed distance is the larger component.
                var corner = qx > 0 && qy > 0;
                var distance = ((corner ? Math.Sqrt(qx * qx + qy * qy) : Math.Max(qx, qy)) - radius) / scale;
                // The body is above this light. Only a finite inner overlap closes the edge gap.
                if (distance <= -InnerOverlapDips || distance >= PaddingDips - 1) continue;
                // Project onto the nearest point of the actual rounded contour.
                // The same perimeter position applies across its outward normal:
                // a lower-border mask must never become a cone from the center.
                var localArc = corner
                    ? halfWidth - radius + radius * Math.Atan2(qx, qy)
                    : qx > qy
                        ? halfWidth - radius + Math.PI * radius / 2 + halfHeight - radius - Math.Abs(dy)
                        : Math.Abs(dx);
                var distanceIndex = Math.Clamp((int)((distance + InnerOverlapDips) * DistanceSteps /
                    (PaddingDips + InnerOverlapDips)), 0, DistanceSteps - 1);
                var right = Width - 1 - x;
                if (right != x)
                    AddSample(x, dx, dy >= 0 ? perimeter - localArc : bottomQuarter + topQuarter + localArc, distanceIndex);
                AddSample(right, -dx, dy >= 0 ? localArc : bottomQuarter + topQuarter - localArc, distanceIndex);
            }

            void AddSample(int x, double dx, double arc, int distanceIndex)
            {
                var offset = Math.Clamp(arc / perimeter, 0, 1) + .75;
                var around = offset < 1 ? offset : offset - 1;
                var aroundIndex = Math.Min(AroundSteps - 1, (int)(around * AroundSteps));
                _fullBins[aroundIndex * MaskWords + distanceIndex / 64] |= 1UL << (distanceIndex % 64);

                ref readonly var projection = ref _projection[vertical ? y : x];
                var outward = vertical ? edge == TaskbarEdge.Left ? dx : -dx : rowOutward;
                var projectedDistance = (outward - projection.SourceY) / scale;
                var coverage = 0d;
                var projectedLookup = 0;
                if (projectedDistance > -InnerOverlapDips && projectedDistance < PaddingDips - 1)
                {
                    var projectedDistanceIndex = Math.Clamp((int)((projectedDistance + InnerOverlapDips) * DistanceSteps /
                        (PaddingDips + InnerOverlapDips)), 0, DistanceSteps - 1);
                    coverage = projection.Coverage;
                    if (projection.Lateral > 0)
                        coverage *= Gaussian(projection.Lateral / (1.8 + .45 * Math.Max(0, projectedDistance)));
                    projectedLookup = projection.Around * DistanceSteps + projectedDistanceIndex;
                    if (coverage > 0)
                        _projectedBins[projection.Around * MaskWords + projectedDistanceIndex / 64] |= 1UL << (projectedDistanceIndex % 64);
                }
                _samples.Add(new Sample(y * Width + x, aroundIndex * DistanceSteps + distanceIndex,
                    projectedLookup, (float)coverage));
            }
        }
    }

    // The simplified glow projects from one inward-facing edge. Every
    // pixel on a normal shares the same source point, arc and feather.
    // Build these once per column (or row on a vertical taskbar).
    private void BuildProjection(bool vertical, double halfWidth, double halfHeight,
        double bottomQuarter, double topQuarter, double perimeter)
    {
        var length = vertical ? Height : Width;
        if (_projection.Length < length) _projection = new Projection[(length + 255) / 256 * 256];
        var halfSpan = vertical ? halfHeight : halfWidth;
        var halfDepth = vertical ? halfWidth : halfHeight;
        var centerArc = _edge switch
        {
            TaskbarEdge.Bottom => bottomQuarter + topQuarter,
            TaskbarEdge.Left => bottomQuarter,
            TaskbarEdge.Right => perimeter - bottomQuarter,
            _ => 0d,
        };
        for (var i = 1; i < length - 1; i++)
        {
            var offset = i + .5 - PaddingPixels - halfSpan;
            var along = _edge is TaskbarEdge.Bottom or TaskbarEdge.Left ? -offset : offset;
            var radius = (vertical ? offset < 0 : _edge == TaskbarEdge.Bottom) ? _shape.TopRadius : _shape.BottomRadius;
            var tangent = halfSpan - radius;
            var sourceEndX = tangent + radius / Math.Sqrt(2);
            var sourceX = Math.Min(Math.Abs(along), sourceEndX);
            var cornerX = Math.Max(0, sourceX - tangent);
            var sourceY = halfDepth - radius + Math.Sqrt(Math.Max(0, radius * radius - cornerX * cornerX));
            var sourceArc = sourceX <= tangent ? sourceX : tangent + radius * Math.Asin(cornerX / radius);
            var arc = (perimeter + centerArc + (along >= 0 ? sourceArc : -sourceArc)) % perimeter;
            var around = Math.Min(AroundSteps - 1, (int)(((arc / perimeter + .75) % 1) * AroundSteps));
            var cornerEnd = tangent + Math.PI * radius / 4;
            var feather = Math.Max(_scale, Math.PI * radius / 16);
            var coverage = Math.Clamp((cornerEnd + feather / 2 - sourceArc) / feather, 0, 1);
            coverage = coverage * coverage * (3 - 2 * coverage);
            var lateral = Math.Max(0, Math.Abs(along) - sourceEndX) / _scale;
            _projection[i] = new Projection(sourceY, coverage, lateral, around);
        }
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int PaddingPixels { get; }
    public int PixelCount => checked(Width * Height);
    public int[] Pixels { get; private set; } = [];

    public bool Render(double phase, double brightness, IReadOnlyList<double>? bands = null, double simplification = 0)
    {
        brightness = double.IsFinite(brightness) ? Math.Clamp(brightness, 0, 1) : 0;
        // Round before the transparent-frame shortcut. Otherwise a sub-step
        // fade after a resize could reuse lit pixels from the previous shape.
        brightness = Math.Round(brightness * 1024) / 1024;
        if (brightness == 0)
        {
            if (_hasRenderedFrame && _lastBrightness == 0 && !_geometryDirty) return false;
            Array.Clear(Pixels, 0, PixelCount);
            _lastBrightness = 0;
            _hasRenderedFrame = true;
            _geometryDirty = false;
            return true;
        }
        phase = double.IsFinite(phase) ? phase : 0;
        simplification = double.IsFinite(simplification) ? Math.Clamp(simplification, 0, 1) : 0;
        // Sub-byte opacity changes need no new bitmap/upload. This also lets
        // settled reduced-motion frames remain idle while their envelope runs.
        simplification = Math.Round(simplification * 1024) / 1024;
        var sameBands = true;
        for (var i = 0; i < _frameBands.Length; i++)
        {
            var value = bands is not null && i < bands.Count && double.IsFinite(bands[i]) ? Math.Clamp(bands[i], 0, 1) : 0;
            sameBands &= _frameBands[i] == value;
            _frameBands[i] = value;
        }
        var sameLight = _hasRenderedFrame && sameBands && phase == _lastPhase && brightness == _lastBrightness;
        if (sameLight && !_geometryDirty && simplification == _lastSimplification) return false;
        if (!sameLight) Array.Clear(_computedBins);
        _lastPhase = phase;
        _lastBrightness = brightness;
        _lastSimplification = simplification;
        _hasRenderedFrame = true;
        double Band(int i) => _frameBands[i % 6];
        var peak = 0d;
        for (var index = 0; index < 6; index++) peak = Math.Max(peak, Band(index));
        var colorTravel = phase * .095;
        var centers = (Orange: .08 + colorTravel + .035 * Math.Sin(phase * .6),
            Pink: .42 + colorTravel + .045 * Math.Sin(phase * .55 + 2),
            Blue: .76 + colorTravel + .04 * Math.Sin(phase * .5 + 4));
        var waveCenters = (Orange: .1 + phase * .07 + .1 * Math.Sin(phase * .35),
            Pink: .43 + phase * .08 + .085 * Math.Sin(phase * .41 + 2),
            Blue: .74 + phase * .055 + .09 * Math.Sin(phase * .3 + 4));
        var bloomCenters = (Orange: .04 + phase * .045 + .07 * Math.Sin(phase * .28 + 1),
            Pink: .38 + phase * .05 + .08 * Math.Sin(phase * .32 + 3),
            Blue: .72 + phase * .04 + .07 * Math.Sin(phase * .26 + 5));
        centers = Wrap(centers);
        waveCenters = Wrap(waveCenters);
        bloomCenters = Wrap(bloomCenters);
        Span<ulong> needed = stackalloc ulong[MaskWords];
        for (var around = 0; around < AroundSteps; around++)
        {
            ulong any = 0;
            for (var word = 0; word < MaskWords; word++)
            {
                var slot = around * MaskWords + word;
                var bins = simplification < 1 ? _fullBins[slot] : 0;
                if (simplification > 0) bins |= _projectedBins[slot];
                needed[word] = bins & ~_computedBins[slot];
                _computedBins[slot] |= bins;
                any |= needed[word];
            }
            if (any == 0) continue;
            var theta = around * (2 * Math.PI / AroundSteps);
            // Audio changes the thickness and diffusion of light around a fixed
            // edge. A broad wave sits inside that light, rather than becoming a
            // separate, displaced outline. Silence has no traveling thickness wave.
            var bandPosition = around * 6d / AroundSteps;
            var bandIndex = (int)bandPosition;
            var fraction = bandPosition - bandIndex;
            fraction = fraction * fraction * (3 - 2 * fraction);
            var pulse = Band(bandIndex) * (1 - fraction) + Band(bandIndex + 1) * fraction;
            var drive = Math.Clamp(.55 * pulse + .45 * peak, 0, 1);
            var motion = Math.Sqrt(drive);
            var wave = .7 * Math.Sin(theta * 2 - phase * 1.1) + .3 * Math.Sin(theta * 3 - phase * .7);
            var crest = .5 + .5 * wave;
            // The wave fills outward from the fixed edge. Its broad crests vary
            // in thickness; there is no displaced ribbon center or moving contour.
            var waveWidth = 1.25 + 10 * motion * crest;
            var bloomWidth = 3.2 + 7 * motion * crest;
            var localLight = .7 + .3 * motion;
            var haloWidth = 8.5 + 1.5 * motion;
            var haloStrength = .16 * brightness * localLight;
            var bloomStrength = .32 * brightness * localLight * (.35 + .65 * motion * crest);
            var waveStrength = Math.Min(.95, 1.65 * brightness * localLight *
                (.2 + .8 * motion) * (.65 + .35 * motion * crest));
            // Broad fields drift at separate speeds in the wave and diffusion.
            // Their overlapping colors accumulate softly outside the fixed core.
            var colorPosition = theta / (2 * Math.PI);
            var baseColor = Palette(colorPosition, centers);
            var waveColor = Palette(colorPosition, waveCenters);
            var bloomColor = Palette(colorPosition, bloomCenters);
            var haloColor = Palette(colorPosition - .08, bloomCenters);
            var coreColor = (R: baseColor.R * .88 + 255 * .12,
                G: baseColor.G * .88 + 255 * .12, B: baseColor.B * .88 + 255 * .12);
            var haloVector = ToBgra(haloColor);
            var bloomVector = ToBgra(bloomColor);
            var waveVector = ToBgra(waveColor);
            var baseVector = ToBgra(baseColor);
            var coreVector = ToBgra(coreColor);
            for (var word = 0; word < MaskWords; word++)
            {
                for (var bits = needed[word]; bits != 0; bits &= bits - 1)
                {
                    var distance = word * 64 + BitOperations.TrailingZeroCount(bits);
                    var profile = DistanceProfiles[distance];
                    var d = profile.Distance;
                    // Independent premultiplied layers, from the widest diffusion to
                    // the attached base light. Gaussian widths are in DIPs at every DPI.
                    var index = around * DistanceSteps + distance;
                    if (Avx.IsSupported && Sse41.IsSupported)
                    {
                        var halo = haloStrength * Gaussian(d / haloWidth);
                        var bloom = bloomStrength * Gaussian(d / bloomWidth);
                        var waveLight = waveStrength * Gaussian(d / waveWidth);
                        var glow = .95 * brightness * profile.BaseLight;
                        var core = .42 * brightness * profile.CoreLight;
                        var color = haloVector * halo;
                        color = Composite(color, bloomVector, bloom);
                        color = Composite(color, waveVector, waveLight);
                        if (glow != 0) color = Composite(color, baseVector, glow);
                        if (core != 0) color = Composite(color, coreVector, core);
                        _lookup[index] = Pack(color * profile.Coverage);
                    }
                    else
                    {
                        double alpha = 0, red = 0, green = 0, blue = 0;
                        Composite(ref alpha, ref red, ref green, ref blue, haloColor,
                            haloStrength * Gaussian(d / haloWidth));
                        Composite(ref alpha, ref red, ref green, ref blue, bloomColor,
                            bloomStrength * Gaussian(d / bloomWidth));
                        Composite(ref alpha, ref red, ref green, ref blue, waveColor,
                            waveStrength * Gaussian(d / waveWidth));
                        Composite(ref alpha, ref red, ref green, ref blue, baseColor,
                            .95 * brightness * profile.BaseLight);
                        Composite(ref alpha, ref red, ref green, ref blue, coreColor,
                            .42 * brightness * profile.CoreLight);
                        var coverage = profile.Coverage;
                        alpha *= coverage;
                        var a = (int)Math.Round(255 * alpha);
                        // Premultiplication is essential: straight-alpha RGB leaves colored
                        // residue after fading and dark rectangles on a layered HWND.
                        var r = Math.Min(a, (int)Math.Round(red * coverage));
                        var g = Math.Min(a, (int)Math.Round(green * coverage));
                        var b = Math.Min(a, (int)Math.Round(blue * coverage));
                        _lookup[index] = a << 24 | r << 16 | g << 8 | b;
                    }
                }
            }
        }
        FillPixels(simplification);
        return true;
    }

    private void FillPixels(double simplification)
    {
        if (simplification == 0)
        {
            foreach (ref readonly var sample in CollectionsMarshal.AsSpan(_samples)) Pixels[sample.Pixel] = _lookup[sample.Lookup];
            _geometryDirty = false;
            return;
        }
        foreach (ref readonly var sample in CollectionsMarshal.AsSpan(_samples))
        {
            if (simplification == 1 && sample.SimplifiedCoverage == 0)
            {
                Pixels[sample.Pixel] = 0;
                continue;
            }
            var projected = _lookup[sample.SimplifiedLookup];
            if (simplification == 1 && sample.SimplifiedCoverage == 1)
            {
                Pixels[sample.Pixel] = projected;
                continue;
            }
            var pixel = _lookup[sample.Lookup];
            var coverage = simplification * sample.SimplifiedCoverage;
            // Scale every premultiplied channel together; transparent endpoints
            // must not leave RGB residue when the mode switches repeatedly.
            if (Avx.IsSupported && Sse41.IsSupported)
            {
                var mixed = Unpack(pixel) * (1 - simplification) + Unpack(projected) * coverage;
                var channels = Avx.ConvertToVector128Int32WithTruncation(Avx.RoundToNearestInteger(mixed));
                Pixels[sample.Pixel] = PackBytes(channels);
                continue;
            }
            var a = (int)Math.Round(((uint)pixel >> 24) * (1 - simplification) + ((uint)projected >> 24) * coverage);
            var r = (int)Math.Round(((pixel >> 16) & 255) * (1 - simplification) + ((projected >> 16) & 255) * coverage);
            var g = (int)Math.Round(((pixel >> 8) & 255) * (1 - simplification) + ((projected >> 8) & 255) * coverage);
            var b = (int)Math.Round((pixel & 255) * (1 - simplification) + (projected & 255) * coverage);
            Pixels[sample.Pixel] = a << 24 | r << 16 | g << 8 | b;
        }
        _geometryDirty = false;
    }

    private static double HalfContourLength(double halfWidth, double halfHeight, double radius) =>
        halfWidth + halfHeight + (Math.PI / 2 - 2) * radius;

    private static double Gaussian(double value)
    {
        value = Math.Abs(value);
        if (value >= 8) return 0; // Below byte precision, including the bounded tail.
        var position = value * GaussianStepsPerUnit;
        var index = (int)position;
        var blend = position - index;
        return GaussianSamples[index] + (GaussianSamples[index + 1] - GaussianSamples[index]) * blend;
    }

    private static double[] CreateGaussianSamples()
    {
        var samples = new double[8 * GaussianStepsPerUnit + 1];
        for (var i = 0; i < samples.Length; i++)
        {
            var value = i / (double)GaussianStepsPerUnit;
            samples[i] = Math.Exp(-.5 * value * value);
        }
        return samples;
    }

    private static DistanceProfile[] CreateDistanceProfiles()
    {
        var profiles = new DistanceProfile[DistanceSteps];
        for (var i = 0; i < profiles.Length; i++)
        {
            var distance = (i + .5) * (PaddingDips + InnerOverlapDips) / DistanceSteps - InnerOverlapDips;
            var tail = Math.Clamp((PaddingDips - 1 - distance) / 6, 0, 1);
            var inner = Math.Clamp((distance + InnerOverlapDips) / 1.5, 0, 1);
            var coverage = tail * tail * (3 - 2 * tail) * inner * inner * (3 - 2 * inner);
            profiles[i] = new(distance, coverage, Gaussian(distance / 1.6), Gaussian(distance / .9));
        }
        return profiles;
    }

    // The last lane is the source alpha before applying opacity.
    // CPUs without AVX keep the scalar path.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> ToBgra((double R, double G, double B) color)
        => Avx.IsSupported && Sse41.IsSupported ? Vector256.Create(color.B, color.G, color.R, 1d) : default;

    private static Vector256<double> Composite(Vector256<double> previous, Vector256<double> color, double opacity)
        => color * opacity + previous * (1 - opacity);

    // Round the four channels to nearest-even, then cap each premultiplied
    // color by alpha. Packing stays in BGRA order for the layered window.
    private static int Pack(Vector256<double> color)
    {
        var bytes = Avx.RoundToNearestInteger(color * Vector256.Create(1d, 1d, 1d, 255d));
        var values = Avx.ConvertToVector128Int32WithTruncation(bytes);
        values = Sse41.Min(values, Sse2.Shuffle(values, 255));
        return PackBytes(values);
    }

    private static Vector256<double> Unpack(int pixel) =>
        Avx.ConvertToVector256Double(Sse41.ConvertToVector128Int32(Vector128.CreateScalar(pixel).AsByte()));

    private static int PackBytes(Vector128<int> values)
    {
        var words = Sse2.PackSignedSaturate(values, values);
        return Sse2.PackUnsignedSaturate(words, words).AsInt32().ToScalar();
    }

    private static void Composite(ref double alpha, ref double red, ref double green, ref double blue,
        (double R, double G, double B) color, double opacity)
    {
        var remaining = 1 - opacity;
        alpha = opacity + alpha * remaining;
        red = color.R * opacity + red * remaining;
        green = color.G * opacity + green * remaining;
        blue = color.B * opacity + blue * remaining;
    }

    private static (double Orange, double Pink, double Blue) Wrap((double Orange, double Pink, double Blue) value) =>
        (value.Orange - Math.Floor(value.Orange), value.Pink - Math.Floor(value.Pink), value.Blue - Math.Floor(value.Blue));

    private static (double R, double G, double B) Palette(double position, (double Orange, double Pink, double Blue) centers)
    {
        position -= Math.Floor(position);
        static double Weight(double position, double center, double width)
        {
            var distance = Math.Abs(position - center);
            return Gaussian(Math.Min(distance, 1 - distance) / width);
        }
        // Large overlapping color fields move independently along the perimeter.
        // Normalization keeps a continuous base underneath the soft thickness wave.
        var orange = Weight(position, centers.Orange, .14);
        var pink = Weight(position, centers.Pink, .16);
        var blue = Weight(position, centers.Blue, .17);
        var total = orange + pink + blue;
        return ((255 * orange + 255 * pink + 69 * blue) / total,
            (147 * orange + 79 * pink + 137 * blue) / total,
            (78 * orange + 171 * pink + 255 * blue) / total);
    }
}
