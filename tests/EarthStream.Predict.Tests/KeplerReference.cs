using EarthStream.Predict;

namespace EarthStream.Predict.Tests;

/// <summary>
/// Closed-form two-body reference for an elliptical arc that descends to a sphere: where and when it crosses
/// radius <c>R</c> on the way down. Works in an inertial frame.
/// </summary>
internal static class KeplerReference
{
    public static (double TimeOfFlight, Vec3d Position) SphereImpact(Vec3d r0, Vec3d v0, double mu, double radius)
    {
        Vec3d hVec = Vec3d.Cross(r0, v0);
        double h = hVec.Length;
        double rLen = r0.Length;
        double energy = 0.5 * v0.LengthSquared - mu / rLen;
        double a = -mu / (2 * energy);
        Vec3d eVec = Vec3d.Cross(v0, hVec) / mu - r0 / rLen;
        double e = eVec.Length;
        double p = h * h / mu;

        Vec3d eHat = eVec / e;
        Vec3d qHat = Vec3d.Cross(hVec / h, eHat);

        double nu0 = Math.Atan2(Vec3d.Dot(r0, qHat), Vec3d.Dot(r0, eHat));
        if (nu0 < 0) nu0 += 2 * Math.PI;
        // Descending branch crossing of radius R: true anomaly in (pi, 2pi).
        double nuImpact = 2 * Math.PI - Math.Acos(Math.Clamp((p / radius - 1) / e, -1, 1));

        double meanMotion = Math.Sqrt(mu / (a * a * a));
        double t = (MeanAnomaly(nuImpact, e) - MeanAnomaly(nu0, e)) / meanMotion;
        if (t < 0) t += 2 * Math.PI / meanMotion;

        double rImpact = p / (1 + e * Math.Cos(nuImpact));
        Vec3d pos = (eHat * Math.Cos(nuImpact) + qHat * Math.Sin(nuImpact)) * rImpact;
        return (t, pos);
    }

    private static double MeanAnomaly(double nu, double e)
    {
        double E = 2 * Math.Atan(Math.Sqrt((1 - e) / (1 + e)) * Math.Tan(nu / 2));
        if (E < 0) E += 2 * Math.PI;
        // Keep E on the same revolution as nu (tan(nu/2) folds (pi, 2pi) onto negative values).
        return E - e * Math.Sin(E);
    }
}
