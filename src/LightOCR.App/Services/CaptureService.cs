using LightOCR.App.Interop.Win32;
using LightOCR.App.Models;
using Serilog;
using System.Drawing;
using LightOCR.App.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LightOCR.App.Services;

public static class CaptureService
{
    public static NormalizedImage? CaptureScreen()
    {
        var bounds = ScreenTopologyService.VirtualScreenBounds();
        return CaptureRect(bounds);
    }

    public static async Task WaitForDesktopAsync()
    {
        // Hide() updates the HWND synchronously. Wait one composition cycle where available.
        var flush = Task.Run(User32.DwmFlush);
        if (await Task.WhenAny(flush, Task.Delay(100)) == flush && await flush != 0)
            await Task.Delay(16);
    }

    public static NormalizedImage? CaptureSelection(Rectangle relative)
    {
        var desktop = ScreenTopologyService.VirtualScreenBounds();
        relative.Offset(desktop.Location);
        return CaptureRect(Rectangle.Intersect(desktop, relative), preview: false);
    }

    public static NormalizedImage? CaptureRect(Rectangle rect, bool preview = true)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return null;
        try
        {
            var image = Platform.Capture(rect);
            return image != null && preview ? image with { Preview = CreatePreview(image) } : image;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Screen capture failed");
            return null;
        }
    }

    public static BitmapSource CreatePreview(NormalizedImage image)
    {
        // The high byte of a 32-bit BI_RGB desktop capture is unused, not alpha.
        var source = BitmapSource.Create(image.Width, image.Height, 96, 96,
            PixelFormats.Bgr32, null, image.BgraBytes, image.Stride);
        source.Freeze();
        return source;
    }

    private static NormalizedImage CreateCapture(int width, int height, byte[] pixels, bool preview)
    {
        var image = new NormalizedImage(width, height, width * 4, pixels, $"截图 ({width}×{height})");
        return preview ? image with { Preview = CreatePreview(image) } : image;
    }

    public static NormalizedImage? CaptureRegion(NormalizedImage fullScreen,
        System.Drawing.Rectangle region, bool preview = true)
    {
        var imageBounds = new System.Drawing.Rectangle(0, 0, fullScreen.Width, fullScreen.Height);
        var safeRegion = System.Drawing.Rectangle.Intersect(imageBounds, region);
        if (safeRegion.Width <= 0 || safeRegion.Height <= 0)
            return null;

        int targetStride = safeRegion.Width * 4;
        var cropped = GC.AllocateUninitializedArray<byte>(checked(targetStride * safeRegion.Height));
        for (int y = 0; y < safeRegion.Height; y++)
        {
            int srcOffset = (safeRegion.Y + y) * fullScreen.Stride + safeRegion.X * 4;
            int dstOffset = y * targetStride;
            Buffer.BlockCopy(fullScreen.BgraBytes, srcOffset, cropped, dstOffset, targetStride);
        }

        return CreateCapture(safeRegion.Width, safeRegion.Height, cropped, preview);
    }
}
