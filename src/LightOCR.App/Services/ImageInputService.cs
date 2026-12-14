using LightOCR.App.Interop;
using LightOCR.App.Models;
using Serilog;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LightOCR.App.Services;

public class ImageInputService
{
    private static readonly int[] RetryMs = [20, 50, 100, 180];

    public async Task<NormalizedImage?> FromFileAsync(string filePath)
    {
        try
        {
            return await Task.Run(() =>
            {
                if (!File.Exists(filePath)) return null;
                var image = Platform.Open(filePath);
                return image == null ? null : WithPreview(image);
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Image decode failed");
            return null;
        }
    }

    internal async Task<(NormalizedImage? Image, uint Sequence, string? Error)> ReadClipboardAsync(uint sequence)
    {
        for (int i = 0; ; i++)
        {
            var result = await Task.Run(() =>
            {
                var read = Platform.Paste(sequence);
                return (read.Status, Image: read.Image == null ? null : WithPreview(read.Image), read.Sequence);
            });
            sequence = result.Sequence;
            if (result.Image != null) return (result.Image, sequence, null);
            if (result.Status == PlatformStatus.Busy && i < RetryMs.Length)
            {
                await Task.Delay(RetryMs[i]);
                continue;
            }
            return (null, sequence, result.Status switch
            {
                PlatformStatus.NoImage => "剪贴板中没有图片，请先复制截图或图片文件",
                PlatformStatus.Busy => "剪贴板正被占用，请稍后重试",
                PlatformStatus.TooLarge => "图片尺寸过大，请缩小选区",
                PlatformStatus.Changed => "剪贴板内容已更新，请重新粘贴",
                _ => "无法读取剪贴板中的图片，请重新复制"
            });
        }
    }

    private static NormalizedImage WithPreview(NormalizedImage image)
    {
        var small = Platform.Preview(image);
        var frame = BitmapSource.Create(small.Width, small.Height, 96, 96,
            PixelFormats.Bgra32, null, small.BgraBytes, small.Stride);
        frame.Freeze();
        return image with { Preview = frame };
    }
}
