using LightOCR.App.Models;
using System.Drawing;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace LightOCR.App.Interop;

// Values and signatures must match src/LightOCR.Platform/src/lib.rs.
internal enum PlatformStatus { Ok, Busy, NoImage, Invalid, TooLarge, Changed, SystemError, Cancelled, OverlayUnavailable }

internal static class Platform
{
    private const string Library = "LightOCR.Platform.dll";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint Allocate(int width, int height);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern PlatformStatus platform_select(int freeze, SafeWaitHandle cancel, Allocate allocate);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern PlatformStatus platform_capture(int x, int y, int w, int h, Allocate allocate);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe PlatformStatus platform_crop(byte* source, nuint bytes,
        int width, int height, int stride, Rectangle rect, Allocate allocate);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "platform_bounds")]
    internal static extern Rectangle Bounds();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "platform_selection")]
    internal static extern Rectangle Selection(Rectangle desktop, int ax, int ay, int bx, int by);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern PlatformStatus platform_file([MarshalAs(UnmanagedType.LPWStr)] string path,
        nuint length, Allocate allocate);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe PlatformStatus platform_preview(byte* source, nuint length, int width,
        int height, Allocate allocate);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern PlatformStatus platform_paste(Allocate allocate, ref uint sequence);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "platform_copy")]
    internal static extern PlatformStatus Copy([MarshalAs(UnmanagedType.LPWStr)] string text,
        nuint length, uint expected);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "platform_sequence")]
    internal static extern uint Sequence();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "platform_has_image")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool HasImage();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "platform_dpi")]
    internal static extern uint Dpi(int x, int y);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, EntryPoint = "platform_hotkey")]
    internal static extern uint Hotkey(nint window, int id, uint modifiers, uint key);

    // The Win32 message pump owns this thread until the selection has ended.
    internal static Task<(PlatformStatus Status, NormalizedImage? Image)> SelectAsync(
        bool freeze, CancellationToken token) => Task.Factory.StartNew(() =>
    {
        using var stop = new ManualResetEvent(false);
        using var registration = token.Register(() => stop.Set());
        if (token.IsCancellationRequested) return (PlatformStatus.Cancelled, (NormalizedImage?)null);
        var (status, image) = Read("截图", allocate => platform_select(freeze ? 1 : 0,
            stop.SafeWaitHandle, allocate));
        return (status, image == null ? null :
            image with { SourceName = $"截图 ({image.Width}×{image.Height})" });
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    internal static NormalizedImage? Capture(System.Drawing.Rectangle rect) =>
        Read($"截图 ({rect.Width}×{rect.Height})",
            allocate => platform_capture(rect.X, rect.Y, rect.Width, rect.Height, allocate)).Image;

    internal static unsafe NormalizedImage? Crop(NormalizedImage source, Rectangle rect)
    {
        PlatformStatus CopyRegion(Allocate allocate)
        {
            fixed (byte* bytes = source.BgraBytes)
                return platform_crop(bytes, (nuint)source.BgraBytes.Length, source.Width,
                    source.Height, source.Stride, rect, allocate);
        }
        var image = Read("截图", CopyRegion).Image;
        return image == null ? null : image with { SourceName = $"截图 ({image.Width}×{image.Height})" };
    }

    internal static unsafe NormalizedImage Preview(NormalizedImage image)
    {
        if (Math.Max(image.Width, image.Height) <= 400) return image;
        PlatformStatus Scale(Allocate allocate)
        {
            fixed (byte* source = image.BgraBytes)
                return platform_preview(source, (nuint)image.BgraBytes.Length,
                    image.Width, image.Height, allocate);
        }
        return Read(image.SourceName, Scale).Image ?? image;
    }

    internal static NormalizedImage? Open(string path) =>
        Read(System.IO.Path.GetFileName(path), allocate => platform_file(path, (nuint)path.Length, allocate)).Image;

    internal static (PlatformStatus Status, NormalizedImage? Image, uint Sequence) Paste(uint expected)
    {
        var result = Read("剪贴板", allocate => platform_paste(allocate, ref expected));
        return (result.Status, result.Image, expected);
    }

    private static (PlatformStatus Status, NormalizedImage? Image) Read(
        string name, Func<Allocate, PlatformStatus> read)
    {
        // Rust writes directly to the final managed image. The callback is synchronous
        // and may be repeated if another clipboard format is tried.
        GCHandle pin = default;
        NormalizedImage? image = null;
        nint Reserve(int width, int height)
        {
            try
            {
                if (width <= 0 || height <= 0 || (long)width * height > 80_000_000) return 0;
                if (pin.IsAllocated) pin.Free();
                var data = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
                image = new NormalizedImage(width, height, width * 4, data, name);
                pin = GCHandle.Alloc(data, GCHandleType.Pinned);
                return pin.AddrOfPinnedObject();
            }
            catch (Exception) { return 0; } // Never unwind a managed exception through Rust.
        }

        try
        {
            var status = read(Reserve);
            return (status, status == PlatformStatus.Ok ? image : null);
        }
        finally
        {
            if (pin.IsAllocated) pin.Free();
        }
    }
}
