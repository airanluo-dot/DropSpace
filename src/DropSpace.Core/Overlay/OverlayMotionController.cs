using System.Numerics;

namespace DropSpace.Core.Overlay;

public readonly record struct OverlayMotionValues(
    double Width,
    double Height,
    double TopOffset,
    double TopRadius,
    double BottomRadius,
    double Opacity,
    double CompactContent,
    double DragContent,
    double ExpandedContent,
    double DropTargetScale,
    double ShadowOpacity = 0)
{
    public const double MinimumDimension = 1;
    public const double MinimumDropTargetScale = 0.75;
    public const double MaximumDropTargetScale = 1.03;

    public static OverlayMotionValues Hidden { get; } = new(
        120,
        12,
        0,
        6,
        6,
        0,
        0,
        0,
        0,
        0.92,
        0);

    /// <summary>
    /// Projects spring output into the semantic range accepted by WinUI and Win32 geometry APIs.
    /// The spring channels intentionally retain their unconstrained velocity so a target reversal
    /// remains fluid; only the values exposed to rendering are clamped.
    /// </summary>
    public OverlayMotionValues ProjectToSafeRange()
    {
        var width = Math.Max(MinimumDimension, FiniteOr(Width, Hidden.Width));
        var height = Math.Max(MinimumDimension, FiniteOr(Height, Hidden.Height));
        var maximumRadius = Math.Min(width, height) / 2;
        return new OverlayMotionValues(
            width,
            height,
            Math.Max(0, FiniteOr(TopOffset, Hidden.TopOffset)),
            Math.Clamp(FiniteOr(TopRadius, 0), 0, maximumRadius),
            Math.Clamp(FiniteOr(BottomRadius, 0), 0, maximumRadius),
            Math.Clamp(FiniteOr(Opacity, 0), 0, 1),
            Math.Clamp(FiniteOr(CompactContent, 0), 0, 1),
            Math.Clamp(FiniteOr(DragContent, 0), 0, 1),
            Math.Clamp(FiniteOr(ExpandedContent, 0), 0, 1),
            Math.Clamp(
                FiniteOr(DropTargetScale, 1),
                MinimumDropTargetScale,
                MaximumDropTargetScale),
            Math.Clamp(FiniteOr(ShadowOpacity, 0), 0, 1));
    }

    internal bool HasFiniteValues() =>
        double.IsFinite(Width) && double.IsFinite(Height) && double.IsFinite(TopOffset) &&
        double.IsFinite(TopRadius) && double.IsFinite(BottomRadius) && double.IsFinite(Opacity) &&
        double.IsFinite(CompactContent) && double.IsFinite(DragContent) && double.IsFinite(ExpandedContent) &&
        double.IsFinite(DropTargetScale) && double.IsFinite(ShadowOpacity);

    public bool IsApiSafe()
    {
        var maximumRadius = Math.Min(Width, Height) / 2;
        return HasFiniteValues() &&
               Width >= MinimumDimension &&
               Height >= MinimumDimension &&
               TopOffset >= 0 &&
               TopRadius is >= 0 && TopRadius <= maximumRadius &&
               BottomRadius is >= 0 && BottomRadius <= maximumRadius &&
               Opacity is >= 0 and <= 1 &&
               CompactContent is >= 0 and <= 1 &&
               DragContent is >= 0 and <= 1 &&
               ExpandedContent is >= 0 and <= 1 &&
               ShadowOpacity is >= 0 and <= 1 &&
               DropTargetScale is >= MinimumDropTargetScale and <= MaximumDropTargetScale;
    }

    private static double FiniteOr(double value, double fallback) => double.IsFinite(value) ? value : fallback;
}

/// <summary>
/// A real-time, interruptible damped-spring controller. It owns no timer: callers request frames
/// only while <see cref="IsAnimating"/> is true and may replace the target at any point.
/// </summary>
public sealed class OverlayMotionController
{
    private const double MinimumStepSeconds = 1d / 1_000d;
    private const double MaximumCatchUpSeconds = 1d / 4d;
    private readonly OverlayMotionProfileSet _profiles;
    private const int ChannelCount = 11;
    private const uint GeometryChannels = (1u << 5) - 1;
    private readonly SpringChannel[] _channels = new SpringChannel[ChannelCount];
    private uint _moving;
    private uint _pending;
    private OverlayMotionValues _target;

    public OverlayMotionController(
        OverlayMotionValues initial,
        OverlayMotionProfileSet? profiles = null)
    {
        Validate(initial);
        _profiles = profiles ?? OverlayMotionProfileSet.Default;
        if (!_profiles.IsValid)
        {
            throw new ArgumentException("The overlay motion profile set is invalid.", nameof(profiles));
        }

        Current = initial.ProjectToSafeRange();
        _target = Current;
        for (var i = 0; i < _channels.Length; i++)
            _channels[i] = new SpringChannel(ChannelValue(Current, i), GetChannel(i), _profiles);
    }

    public OverlayMotionValues Current { get; private set; }

    public OverlayMotionValues Target => _target;

    public bool IsAnimating => _moving != 0;

    public bool IsGeometryAnimating => (_moving & GeometryChannels) != 0;

    public OverlayMotionProfileSet Profiles => _profiles;

    public void SetTarget(OverlayMotionValues target, bool reducedMotion)
    {
        Validate(target);
        // A settled capsule releases straight into expansion. Give geometry
        // a small initial velocity proportional to travel, without changing
        // the first pose. An in-flight reversal keeps its own velocity.
        var release = !reducedMotion && _moving == 0 && Current == _target &&
            Current.CompactContent == 1 && target.ExpandedContent == 1;
        _target = target;
        // A target inside the rest tolerance is not animating, but needs
        // one integration visit to snap to the exact target and zero velocity.
        _pending = (1u << ChannelCount) - 1;
        _moving = 0;
        for (var index = 0; index < _channels.Length; index++)
        {
            var channel = _channels[index];
            channel.Target = ChannelValue(target, index);
            channel.SetProfile(reducedMotion);
            if (release && index < 5)
                channel.Velocity = (channel.Target - channel.Value) * (.2 * channel.Profile.AngularFrequency);
            if (!channel.IsSettled) _moving |= 1u << index;
        }
    }

    public bool Step(TimeSpan elapsed)
    {
        var requestedSeconds = elapsed.TotalSeconds;
        if (!double.IsFinite(requestedSeconds) || requestedSeconds <= 0)
        {
            requestedSeconds = MinimumStepSeconds;
        }

        // Consume ordinary dropped-frame time so motion remains wall-clock honest. A long
        // suspend/resume interval is not simulated with an unbounded loop; it settles directly
        // to the already-authorized target and cannot leave unsafe geometry behind.
        if (requestedSeconds > MaximumCatchUpSeconds)
        {
            SnapTo(_target);
            return false;
        }

        if (_pending == 0) return false;

        var seconds = Math.Max(requestedSeconds, MinimumStepSeconds);
        var pending = _pending;
        var moving = 0u;
        // Consecutive channels share one transfer matrix for this actual frame
        // interval. No substeps, per-frame allocations or fixed refresh assumption.
        var previous = default(OverlaySpringProfile);
        var transfer = default(SpringTransfer);
        while (pending != 0)
        {
            var index = BitOperations.TrailingZeroCount(pending);
            pending &= pending - 1;
            var channel = _channels[index];
            if (previous != channel.Profile)
            {
                previous = channel.Profile;
                transfer = SpringTransfer.For(previous, seconds);
            }
            channel.Step(transfer);
            if (!channel.IsSettled) moving |= 1u << index;
        }

        _moving = _pending = moving;
        Current = FromChannels(_channels).ProjectToSafeRange();
        return IsAnimating;
    }

    public void SnapTo(OverlayMotionValues values)
    {
        Validate(values);
        _target = values;
        _moving = _pending = 0;
        for (var index = 0; index < _channels.Length; index++)
        {
            _channels[index].Value = _channels[index].Target = ChannelValue(values, index);
            _channels[index].Velocity = 0;
        }

        Current = values.ProjectToSafeRange();
    }

    public void PulseDropTarget(double scale)
    {
        if (!double.IsFinite(scale) ||
            scale is < OverlayMotionValues.MinimumDropTargetScale or > OverlayMotionValues.MaximumDropTargetScale)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        const int index = 9;
        var channel = _channels[index];
        channel.Value = Math.Clamp(scale, 1 - 0.03, 1);
        channel.Velocity = 0;
        _pending |= 1u << index;
        if (channel.IsSettled) _moving &= ~(1u << index);
        else _moving |= 1u << index;
        Current = FromChannels(_channels).ProjectToSafeRange();
    }

    private static OverlayMotionChannel GetChannel(int index) => index switch
    {
        <= 4 => OverlayMotionChannel.Geometry,
        5 => OverlayMotionChannel.SurfaceOpacity,
        <= 8 => OverlayMotionChannel.ContentTransition,
        9 => OverlayMotionChannel.InteractionFeedback,
        10 => OverlayMotionChannel.ShadowElevation,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    private static double ChannelValue(in OverlayMotionValues values, int index) => index switch
    {
        0 => values.Width,
        1 => values.Height,
        2 => values.TopOffset,
        3 => values.TopRadius,
        4 => values.BottomRadius,
        5 => values.Opacity,
        6 => values.CompactContent,
        7 => values.DragContent,
        8 => values.ExpandedContent,
        9 => values.DropTargetScale,
        10 => values.ShadowOpacity,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    private static OverlayMotionValues FromChannels(SpringChannel[] channels) => new(
        channels[0].Value,
        channels[1].Value,
        channels[2].Value,
        channels[3].Value,
        channels[4].Value,
        channels[5].Value,
        channels[6].Value,
        channels[7].Value,
        channels[8].Value,
        channels[9].Value,
        channels[10].Value);

    private static void Validate(OverlayMotionValues values)
    {
        if (!values.HasFiniteValues() ||
            values.Width <= 0 ||
            values.Height <= 0 ||
            values.TopOffset < 0 ||
            values.TopRadius < 0 ||
            values.BottomRadius < 0 ||
            values.Opacity is < 0 or > 1 ||
            values.CompactContent is < 0 or > 1 ||
            values.DragContent is < 0 or > 1 ||
            values.ExpandedContent is < 0 or > 1 ||
            values.ShadowOpacity is < 0 or > 1 ||
            values.DropTargetScale is < OverlayMotionValues.MinimumDropTargetScale or > OverlayMotionValues.MaximumDropTargetScale ||
            values.TopRadius > Math.Min(values.Width, values.Height) / 2 ||
            values.BottomRadius > Math.Min(values.Width, values.Height) / 2)
        {
            throw new ArgumentOutOfRangeException(nameof(values));
        }
    }

    // Closed form of x'' + 2ζωx' + ω²x = 0, where x is the displacement
    // from the latest target. Position and velocity both survive a reversal.
    private readonly record struct SpringTransfer(double XX, double XV, double VX, double VV)
    {
        public static SpringTransfer For(OverlaySpringProfile profile, double seconds)
        {
            if (profile.IsInstant) return default;
            var omega = profile.AngularFrequency;
            var decay = omega * profile.DampingRatio;
            var discriminant = omega * omega - decay * decay;
            double c, s;
            if (discriminant > 0)
            {
                var frequency = Math.Sqrt(discriminant);
                var (sin, cos) = Math.SinCos(frequency * seconds);
                var envelope = Math.Exp(-decay * seconds);
                c = envelope * cos;
                s = envelope * sin / frequency;
            }
            else if (discriminant < 0)
            {
                var frequency = Math.Sqrt(-discriminant);
                var slow = Math.Exp((-decay + frequency) * seconds);
                var fast = Math.Exp((-decay - frequency) * seconds);
                c = (slow + fast) / 2;
                s = (slow - fast) / (2 * frequency);
            }
            else
            {
                c = Math.Exp(-decay * seconds);
                s = c * seconds;
            }
            return new(c + decay * s, s, -omega * omega * s, c - decay * s);
        }
    }

    private sealed class SpringChannel(
        double value,
        OverlayMotionChannel motionChannel,
        OverlayMotionProfileSet profiles)
    {
        private readonly OverlayMotionChannel _motionChannel = motionChannel;
        private readonly OverlayMotionProfileSet _profiles = profiles;
        private OverlaySpringProfile _profile = profiles.GetSpring(motionChannel, false);

        public double Value { get; set; } = value;

        public double Target { get; set; } = value;

        public double Velocity { get; set; }

        public bool IsSettled =>
            Math.Abs(Target - Value) <= _profile.RestDistance &&
            Math.Abs(Velocity) <= _profile.RestSpeed;

        public void SetProfile(bool reducedMotion) =>
            _profile = _profiles.GetSpring(_motionChannel, reducedMotion);

        public OverlaySpringProfile Profile => _profile;

        public void Step(SpringTransfer transfer)
        {
            if (IsSettled)
            {
                Value = Target;
                Velocity = 0;
                return;
            }

            var distance = Value - Target;
            Value = Target + transfer.XX * distance + transfer.XV * Velocity;
            Velocity = transfer.VX * distance + transfer.VV * Velocity;

            if (!double.IsFinite(Value) || !double.IsFinite(Velocity))
            {
                Value = Target;
                Velocity = 0;
            }

            if (IsSettled)
            {
                Value = Target;
                Velocity = 0;
            }
        }
    }
}

public enum OverlayVisualPhase
{
    Invisible,
    Entering,
    Visible,
    Exiting,
    Reversing,
}
