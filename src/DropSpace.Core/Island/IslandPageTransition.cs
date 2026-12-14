namespace DropSpace.Core.Island;

/// <summary>Frame-driven page crossfade. Retargeting preserves every visible page's progress.</summary>
public sealed class IslandPageTransition
{
    private static readonly int Count = Enum.GetValues<IslandPage>().Length;
    private readonly double[] _progress = new double[Count];
    private readonly double[] _velocity = new double[Count];
    public double Position { get; private set; } = (int)IslandPage.Files;
    public IslandPageTransition() => _progress[(int)IslandPage.Files] = 1;
    public IslandPage Target { get; private set; } = IslandPage.Files;
    public bool IsAnimating { get; private set; }
    public double Progress(IslandPage page) => _progress[(int)page];
    public void Select(IslandPage page, bool immediate)
    {
        if (!Enum.IsDefined(page)) throw new ArgumentOutOfRangeException(nameof(page));
        Target = page;
        if (immediate)
        {
            for (var i = 0; i < _progress.Length; i++) _progress[i] = i == (int)page ? 1 : 0;
            Array.Clear(_velocity);
            Position = (int)page;
            IsAnimating = false;
        }
        else IsAnimating = _progress[(int)page] != 1 || _velocity[(int)page] != 0;
    }
    public void Step(TimeSpan elapsed)
    {
        if (!IsAnimating || elapsed <= TimeSpan.Zero) return;
        // Every page follows the same critically damped response. Their weights
        // sum to one, even when a third page interrupts a crossfade. The weighted
        // position anchors all translations without switching direction abruptly.
        const double frequency = 42;
        var dt = Math.Min(elapsed.TotalSeconds, .25);
        var envelope = Math.Exp(-frequency * dt);
        Position = 0;
        for (var i = 0; i < _progress.Length; i++)
        {
            var target = i == (int)Target ? 1 : 0;
            var distance = _progress[i] - target;
            var shift = (_velocity[i] + frequency * distance) * dt;
            _progress[i] = Math.Clamp(target + (distance + shift) * envelope, 0, 1);
            _velocity[i] = (_velocity[i] - frequency * shift) * envelope;
            Position += i * _progress[i];
        }
        if (_progress[(int)Target] >= .999 && Math.Abs(_velocity[(int)Target]) < .05) Select(Target, true);
    }
}
