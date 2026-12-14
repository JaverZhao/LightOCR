using LightOCR.App.Interop;

namespace LightOCR.App.Services;

public static class DpiService
{
    public static double GetScaleFactor(System.Drawing.Point location) =>
        Platform.Dpi(location.X, location.Y) / 96.0;

    public static System.Windows.Point DipsToPhysical(System.Windows.Point dips, double scale)
        => new(dips.X * scale, dips.Y * scale);

    public static System.Windows.Point PhysicalToDips(System.Windows.Point physical, double scale)
        => new(physical.X / scale, physical.Y / scale);

    public static System.Drawing.Point DipsToPhysical(System.Drawing.Point dips, double scale)
        => new((int)(dips.X * scale), (int)(dips.Y * scale));
}
