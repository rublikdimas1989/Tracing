namespace TopologyPrototype;

/// <summary>Single-phase liquid flow in a round pipe (Darcy–Weisbach).</summary>
public static class Hydraulics
{
    public static double Velocity(double cubicMetresPerDay, double diameter) =>
        cubicMetresPerDay / 86400 / (Math.PI * diameter * diameter / 4);

    /// <summary>Friction pressure loss per metre of pipe, Pa/m.</summary>
    public static double Gradient(double cubicMetresPerDay, double diameter, Settings s)
    {
        if (cubicMetresPerDay <= 0) return 0;
        double v = Velocity(cubicMetresPerDay, diameter);
        double reynolds = v * diameter / s.Viscosity;
        double friction = reynolds < 2300
            ? 64 / reynolds
            : 0.25 / Math.Pow(Math.Log10(s.RoughnessM / (3.7 * diameter) + 5.74 / Math.Pow(reynolds, 0.9)), 2);
        return friction / diameter * s.Density * v * v / 2;
    }
}
