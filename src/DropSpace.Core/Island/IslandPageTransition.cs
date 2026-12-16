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
    private double _searchProgress, _searchVelocity;
    private bool _searchOpen;
    public double SearchProgress => _searchProgress;
    public bool PagesMoving { get; private set; }
    public bool SearchMoving { get; private set; }
    public bool IsAnimating => PagesMoving || SearchMoving;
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
            PagesMoving = false;
        }
        else PagesMoving = _progress[(int)page] != 1 || _velocity[(int)page] != 0;
    }

    // Search is a temporary layer over the selected page. Its depth never
    // changes the four-page position, even halfway through a page change.
    public void SelectSearch(bool open, bool immediate)
    {
        _searchOpen = open;
        var target = open ? 1 : 0;
        if (immediate)
        {
            _searchProgress = target;
            _searchVelocity = 0;
        }
        SearchMoving = _searchProgress != target || _searchVelocity != 0;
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
        void Advance(ref double progress, ref double velocity, double target)
        {
            var distance = progress - target;
            var shift = (velocity + frequency * distance) * dt;
            progress = Math.Clamp(target + (distance + shift) * envelope, 0, 1);
            velocity = (velocity - frequency * shift) * envelope;
        }
        if (SearchMoving)
        {
            var target = _searchOpen ? 1 : 0;
            Advance(ref _searchProgress, ref _searchVelocity, target);
            if (Math.Abs(target - _searchProgress) < .001 && Math.Abs(_searchVelocity) < .05)
                SelectSearch(_searchOpen, true);
        }
        if (!PagesMoving) return;
        Position = 0;
        for (var i = 0; i < _progress.Length; i++)
        {
            Advance(ref _progress[i], ref _velocity[i], i == (int)Target ? 1 : 0);
            Position += i * _progress[i];
        }
        if (_progress[(int)Target] >= .999 && Math.Abs(_velocity[(int)Target]) < .05) Select(Target, true);
    }
}
