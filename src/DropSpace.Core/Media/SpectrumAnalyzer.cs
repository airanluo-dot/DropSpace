using System.Numerics;

namespace DropSpace.Core.Media;

public enum AudioCaptureMode { Stopped, ProcessLoopback, EndpointMeterFallback, Unavailable }
public sealed record SpectrumFrame(AudioCaptureMode CaptureMode, IReadOnlyList<double> Bands, long Revision)
{
    // The halo and artwork background consume peak dB, independently of capsule animation.
    public IReadOnlyList<double> ResponseBands { get; init; } = Bands;
    public static SpectrumFrame Empty { get; } = new(AudioCaptureMode.Stopped, new double[6], 0);
}

/// <summary>Hann-windowed radix-two FFT over actual mono PCM; no synthesized spectrum.</summary>
public sealed class SpectrumAnalyzer
{
    public const int SampleCount = 2_048;
    public const int BandCount = 6;
    // Six-band profile from apple-like-waves v1.0.0 (see THIRD_PARTY_NOTICES.md).
    private static readonly double[] Edges = [20, 81, 170, 527, 1500, 4500, 10000];
    private static readonly double[] Calibration = [1.828, 1.765, 1.324, 1.351, 1.369, 1.424];
    private static readonly double[] Gains = [.706, .706, .433, .433, .339, .300];
    private static readonly double[] Exponents = [1.15, .85, .75, .85, .70, .75];
    private static readonly double[] Punch = [3.45, 2.07, 3.45, 11.5, 1.38, 1.38];
    private static readonly float[] Hann = Enumerable.Range(0, SampleCount)
        .Select(i => (float)(.5 - .5 * Math.Cos(2 * Math.PI * i / SampleCount))).ToArray();
    private static readonly int[] Reversed = BitReversal();
    private static readonly (float[] Real, float[] Imaginary) Twiddles = CreateTwiddles();
    private readonly float[] _pcm = new float[SampleCount];
    private readonly float[] _real = new float[SampleCount];
    private readonly float[] _imaginary = new float[SampleCount];
    private readonly double[] _slow = new double[BandCount];
    private readonly double[] _previous = new double[BandCount], _older = new double[BandCount], _oldest = new double[BandCount];
    private readonly (int Begin, int End)[] _responseBins = new (int, int)[BandCount];
    private readonly double[] _response = new double[BandCount];
    private readonly double _responseAttack, _responseRelease;
    private readonly int _hop;
    private readonly double _binWidth, _slowAlpha;
    private int _write, _pending;
    private int _silentSamples = SampleCount;
    private long _revision;

    public SpectrumAnalyzer(int sampleRate)
    {
        _binWidth = (double)sampleRate / SampleCount;
        _hop = Math.Max(1, (int)Math.Round(sampleRate / 60d));
        // Preserve the original 2048-sample peak-meter attack/release at the new hop size.
        _responseAttack = 1 - Math.Pow(1 - .8, (double)_hop / SampleCount);
        _responseRelease = 1 - Math.Pow(1 - .25, (double)_hop / SampleCount);
        for (var band = 0; band < BandCount; band++)
        {
            var low = 60 * Math.Pow(250, (double)band / BandCount);
            var high = 60 * Math.Pow(250, (double)(band + 1) / BandCount);
            var begin = Math.Clamp((int)(low / _binWidth), 1, SampleCount / 2 - 1);
            _responseBins[band] = (begin, Math.Clamp((int)Math.Ceiling(high / _binWidth), begin + 1, SampleCount / 2));
        }
        _slowAlpha = 1 - Math.Exp(-(double)_hop / sampleRate / .8);
    }

    private static int[] BitReversal()
    {
        var result = new int[SampleCount / 2];
        for (var i = 1; i < result.Length; i++)
            result[i] = (result[i >> 1] >> 1) | ((i & 1) * (SampleCount / 2));
        return result;
    }

    private static (float[], float[]) CreateTwiddles()
    {
        // Each stage has a contiguous slice starting at its half length.
        var real = new float[SampleCount];
        var imaginary = new float[SampleCount];
        for (var half = 2; half < SampleCount; half *= 2)
        {
            var stride = SampleCount / (2 * half);
            for (var j = 0; j < half; j++)
            {
                var angle = -2 * Math.PI * (j * stride) / SampleCount;
                real[half + j] = (float)Math.Cos(angle);
                imaginary[half + j] = (float)Math.Sin(angle);
            }
        }
        return (real, imaginary);
    }

    private void Transform()
    {
        // Bit reversal places real samples half a window apart in adjacent
        // slots. Fold the first butterfly (twiddle 1) into the window pass.
        Array.Clear(_imaginary);
        for (var i = 0; i < SampleCount / 2; i++)
        {
            var j = i + SampleCount / 2;
            var a = _pcm[(_write + i) & (SampleCount - 1)] * Hann[i];
            var b = _pcm[(_write + j) & (SampleCount - 1)] * Hann[j];
            var index = Reversed[i];
            _real[index] = a + b;
            _real[index + 1] = a - b;
        }
        var (cos, sin) = Twiddles;
        for (var half = 2; half < SampleCount; half *= 2)
        {
            // All lengths are powers of two. A stage fits whole vectors
            // or is handled by the same scalar operations in the same order.
            if (Vector.IsHardwareAccelerated && half >= Vector<float>.Count)
            {
                for (var start = 0; start < SampleCount; start += half * 2)
                {
                    for (var j = 0; j < half; j += Vector<float>.Count)
                    {
                        var i = start + j;
                        var wx = new Vector<float>(cos, half + j);
                        var wy = new Vector<float>(sin, half + j);
                        var x = new Vector<float>(_real, i + half);
                        var y = new Vector<float>(_imaginary, i + half);
                        var rx = wx * x - wy * y;
                        var ry = wx * y + wy * x;
                        var ex = new Vector<float>(_real, i);
                        var ey = new Vector<float>(_imaginary, i);
                        (ex + rx).CopyTo(_real, i);
                        (ey + ry).CopyTo(_imaginary, i);
                        (ex - rx).CopyTo(_real, i + half);
                        (ey - ry).CopyTo(_imaginary, i + half);
                    }
                }
                continue;
            }
            for (var j = 0; j < half; j++)
            {
                var wx = cos[half + j];
                var wy = sin[half + j];
                for (var i = j; i < SampleCount; i += half * 2)
                {
                    var x = _real[i + half];
                    var y = _imaginary[i + half];
                    var rx = wx * x - wy * y;
                    var ry = wx * y + wy * x;
                    var ex = _real[i];
                    var ey = _imaginary[i];
                    _real[i] = ex + rx;
                    _imaginary[i] = ey + ry;
                    _real[i + half] = ex - rx;
                    _imaginary[i + half] = ey - ry;
                }
            }
        }
    }

    public SpectrumFrame? AddSample(double sample)
    {
        var pcm = (float)Math.Clamp(double.IsFinite(sample) ? sample : 0, -1, 1);
        _pcm[_write] = pcm;
        if (pcm != 0) _silentSamples = 0;
        else if (_silentSamples < SampleCount) _silentSamples++;
        _write = (_write + 1) & (SampleCount - 1);
        return ++_pending < _hop ? null : AnalyzeWindow();
    }

    /// <summary>
    /// Consume interleaved signed 16-bit stereo. An empty buffer represents a
    /// silent packet from the capture client. Emit every hop, even during silence.
    /// </summary>
    public void AddStereoPacket(ReadOnlySpan<short> samples, int frames, Action<SpectrumFrame> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        ArgumentOutOfRangeException.ThrowIfNegative(frames);
        if (!samples.IsEmpty && samples.Length != (long)frames * 2)
            throw new ArgumentException("Expected two samples per stereo frame.", nameof(samples));

        // Never cross the ring end or a spectrum boundary with a single write.
        // A 16-bit pair sums exactly in float and its scale is a power of two.
        var silent = samples.IsEmpty;
        while (frames > 0)
        {
            var count = Math.Min(frames, Math.Min(SampleCount - _write, _hop - _pending));
            var output = _pcm.AsSpan(_write, count);
            if (silent)
            {
                if (_silentSamples < SampleCount) output.Clear();
                _silentSamples = Math.Min(SampleCount, _silentSamples + count);
            }
            else
            {
                var trailingZeros = _silentSamples;
                for (var i = 0; i < count; i++)
                {
                    var sum = samples[2 * i] + samples[2 * i + 1];
                    output[i] = sum * (1f / 65536);
                    trailingZeros = sum == 0 ? trailingZeros + 1 : 0;
                }
                _silentSamples = Math.Min(SampleCount, trailingZeros);
                samples = samples[(count * 2)..];
            }
            _write = (_write + count) & (SampleCount - 1);
            frames -= count;
            _pending += count;
            if (_pending == _hop) publish(AnalyzeWindow());
        }
    }

    private SpectrumFrame AnalyzeWindow()
    {
        _pending = 0;
        // A completely silent window has a known transform. Keep emitting
        // every hop and advancing the same release and punch histories.
        var silent = _silentSamples == SampleCount;
        var levels = new double[BandCount];
        if (!silent) AccumulateBands(levels);

        var scale = 4d / SampleCount * 2 * Math.Sqrt(8d / 3);
        for (var i = 0; i < BandCount; i++)
        {
            var value = Math.Min(1, Math.Pow(levels[i] * scale * Gains[i] / Calibration[i], Exponents[i]));
            _slow[i] += (value - _slow[i]) * _slowAlpha;
            var reference = .5 * _previous[i] + .3 * _older[i] + .2 * _oldest[i];
            var rise = Math.Max(0, value - reference);
            var gate = Math.Clamp(1 - _slow[i] / .35, 0, 1);
            var shape = Math.Clamp((rise - .01) / .05, 0, 1);
            levels[i] = (float)Math.Min(1, value + (Punch[i] * gate + 1.05) * rise * shape);
            _oldest[i] = _older[i];
            _older[i] = _previous[i];
            _previous[i] = value;
        }
        for (var i = 0; i < BandCount; i++)
        {
            var (begin, end) = _responseBins[i];
            var peak = 0f;
            if (!silent)
                for (var bin = begin; bin < end; bin++) peak = Math.Max(peak, _real[bin]);
            var level = Math.Clamp((20 * Math.Log10(Math.Max(peak * (4d / SampleCount), .00001)) + 70) / 70, 0, 1);
            _response[i] += (level - _response[i]) * (level > _response[i] ? _responseAttack : _responseRelease);
        }
        return new(AudioCaptureMode.ProcessLoopback, levels, ++_revision) { ResponseBands = _response.ToArray() };
    }

    private void AccumulateBands(double[] levels)
    {
        Transform();

        // Upstream's coarse six-band path packs DC/Nyquist together and weights
        // the first bin crossing each edge by the width of the preceding band.
        var band = 0;
        for (var bin = 0; bin < SampleCount / 2; bin++)
        {
            var hz = bin * _binWidth;
            var raw = bin == 0
                ? float.Hypot(_real[0], _real[SampleCount / 2])
                : float.Hypot(_real[bin], _imaginary[bin]);
            // No further butterfly reads this bin. Reuse its storage for
            // peak measurements, preserving full precision in the band sum.
            _real[bin] = raw;
            double magnitude = raw;
            var low = Edges[band];
            var high = Edges[band + 1];
            if (hz < low || hz > high)
            {
                while (band < BandCount - 1 && hz >= Edges[band + 1]) band++;
                magnitude /= high - low;
            }
            levels[band] += magnitude;
        }
    }
}
