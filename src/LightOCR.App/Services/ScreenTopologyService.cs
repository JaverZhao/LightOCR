using LightOCR.App.Interop;
using System.Windows.Forms;

namespace LightOCR.App.Services;

public sealed class ScreenTopologyInfo
{
    public System.Drawing.Rectangle Bounds { get; init; }
    public System.Drawing.Rectangle WorkingArea { get; init; }
    public string DeviceName { get; init; } = "";
    public bool IsPrimary { get; init; }
    public double ScaleFactor { get; init; } = 1.0;
}

public static class ScreenTopologyService
{
    public static ScreenTopologyInfo[] GetAllScreens()
    {
        return Screen.AllScreens.Select(s => new ScreenTopologyInfo
        {
            Bounds = s.Bounds,
            WorkingArea = s.WorkingArea,
            DeviceName = s.DeviceName,
            IsPrimary = s.Primary,
            ScaleFactor = DpiService.GetScaleFactor(s.Bounds.Location)
        }).ToArray();
    }

    public static System.Drawing.Rectangle VirtualScreenBounds() => Platform.Bounds();
}
