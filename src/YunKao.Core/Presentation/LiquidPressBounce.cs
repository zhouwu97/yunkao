namespace YunKao.Core.Presentation;

/// <summary>Whole-control press feedback: a small, quick swell while held and one short rebound on release.</summary>
public sealed class LiquidPressBounce
{
    private double _velocity;
    public double Value { get; private set; }
    public bool Held { get; private set; }
    public bool Moving => Math.Abs((Held ? 1 : 0) - Value) > .0005 || Math.Abs(_velocity) > .01;

    /// <summary>Scale added at full press. Wide bars are capped so their ends move by at most 9 DIP each.</summary>
    public static double Growth(double width, bool round = false)
        => round ? .08 : width > 0 ? Math.Min(.04, 18 / width) : 0;

    /// <summary>Spring stiffness and damping derived from duration and bounce.</summary>
    internal static (double Stiffness, double Damping) Tuning(bool held) => held ? Spring(.25, .15) : Spring(.35, .25);
    private static (double, double) Spring(double seconds, double bounce)
        => (Math.Pow(2 * Math.PI / seconds, 2), 4 * Math.PI * (1 - bounce) / seconds);

    public void Press() => Held = true;
    public void Release() => Held = false;
    public void Reset() { Held = false; Value = _velocity = 0; }

    public void Advance(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return;
        var (stiffness, damping) = Tuning(Held);
        double target = Held ? 1 : 0;
        for (double left = Math.Min(seconds, .08); left > 1e-9;)
        {
            double dt = Math.Min(left, 1d / 240);
            _velocity += ((target - Value) * stiffness - _velocity * damping) * dt;
            Value += _velocity * dt;
            left -= dt;
        }
        if (!Moving) { Value = target; _velocity = 0; }
    }
}
