namespace DropSpace.Core.Media;

/// <summary>Expire a stopped packet stream; this never synthesizes new audio energy.</summary>
public static class SpectrumFreshnessPolicy
{
    private static readonly double[] SilentBands = new double[SpectrumAnalyzer.BandCount];

    public static SpectrumFrame Apply(SpectrumFrame frame, TimeSpan age, SpectrumFrame? previous = null)
    {
        if (frame.CaptureMode != AudioCaptureMode.ProcessLoopback) return frame;
        var seconds = age.TotalSeconds;
        // Several normal 2048-sample packets may elapse before UI delivery. Only
        // a continued absence starts the smooth decline shared by meter and halo.
        if (seconds >= 0 && seconds <= 0.15) return frame;
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= 0.6)
        {
            // The capsule springs still advance at every tick. Until a new
            // observation arrives their fully faded target is immutable.
            if (previous is { CaptureMode: AudioCaptureMode.ProcessLoopback } && previous.Revision == frame.Revision &&
                ReferenceEquals(previous.Bands, SilentBands) && ReferenceEquals(previous.ResponseBands, SilentBands))
                return previous;
            return frame with { Bands = SilentBands, ResponseBands = SilentBands };
        }
        var t = (seconds - 0.15) / 0.45;
        var gain = 1 - t * t * (3 - 2 * t);
        var bands = Decay(frame.Bands, gain);
        return frame with
        {
            Bands = bands,
            ResponseBands = ReferenceEquals(frame.Bands, frame.ResponseBands) ? bands : Decay(frame.ResponseBands, gain),
        };
    }

    private static double[] Decay(IReadOnlyList<double> levels, double gain)
    {
        var result = new double[levels.Count];
        for (var index = 0; index < result.Length; index++)
        {
            var value = levels[index];
            result[index] = double.IsFinite(value) ? Math.Clamp(value, 0, 1) * gain : 0;
        }
        return result;
    }
}
