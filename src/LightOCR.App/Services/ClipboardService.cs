using LightOCR.App.Interop;
using Serilog;

namespace LightOCR.App.Services;

public class ClipboardService
{
    private readonly Func<string, uint, PlatformStatus> _write;
    private static readonly int[] RetryDelaysMs = [50, 100, 200];

    public ClipboardService() : this((text, expected) => Platform.Copy(text, (nuint)text.Length, expected)) { }

    internal ClipboardService(Func<string, bool> write) : this((text, _) =>
        write(text) ? PlatformStatus.Ok : PlatformStatus.Busy) { }

    internal ClipboardService(Func<string, uint, PlatformStatus> write) => _write = write;

    public async Task<bool> CopyTextAsync(string text) =>
        await WriteAsync(text, 0) == PlatformStatus.Ok;

    internal async Task<PlatformStatus> AutoCopyAsync(string text, uint expected, CancellationToken token = default) =>
        expected == 0 ? PlatformStatus.Changed : await WriteAsync(text, expected, token);

    private async Task<PlatformStatus> WriteAsync(string text, uint expected, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(text)) return PlatformStatus.Invalid;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var result = _write(text, expected);
                if (result != PlatformStatus.Busy || attempt == RetryDelaysMs.Length)
                    return result;
            }
            catch (Exception ex)
            {
                if (attempt == RetryDelaysMs.Length)
                {
                    Log.Warning(ex, "Clipboard unavailable after retries");
                    return PlatformStatus.SystemError;
                }
            }
            await Task.Delay(RetryDelaysMs[attempt], token);
        }
    }
}
