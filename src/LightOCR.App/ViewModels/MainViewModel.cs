using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightOCR.App.Interop;
using LightOCR.App.Models;
using LightOCR.App.Services;
using Serilog;
using System.IO;
using System.Windows.Media.Imaging;

namespace LightOCR.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly ImageInputService _imageInput;
    public OcrCoordinator Engine { get; }
    private readonly Func<Settings> _getSettings;
    private readonly Action<string>? _notify;
    private readonly ClipboardService _clipboard;
    private readonly SettingsService _settingsService;
    private readonly Func<Task>? _screenshotAction;
    private readonly Action? _settingsAction;
    private readonly Action? _showMainWindowAction;

    // Commands are dispatched on the UI thread. Keep only the newest waiting input.
    private readonly SemaphoreSlim _inputGate = new(1);
    private CancellationTokenSource? _latest;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = "就绪";

    [ObservableProperty]
    private NormalizedImage? _currentImage;

    [ObservableProperty]
    private BitmapSource? _imagePreview;

    [ObservableProperty]
    private string _ocrResultText = string.Empty;

    [ObservableProperty]
    private string _ocrElapsed = string.Empty;

    [ObservableProperty]
    private bool _hasResult;

    public MainViewModel(
        ImageInputService imageInput,
        OcrCoordinator ocrCoordinator,
        ClipboardService clipboard,
        Func<Task>? screenshotAction = null,
        SettingsService? settingsService = null,
        Action? settingsAction = null,
        Action? showMainWindowAction = null,
        Func<Settings>? getSettings = null,
        Action<string>? notify = null)
    {
        _imageInput = imageInput;
        Engine = ocrCoordinator;
        _clipboard = clipboard;
        _screenshotAction = screenshotAction;
        _settingsService = settingsService ?? new SettingsService();
        _settingsAction = settingsAction;
        _showMainWindowAction = showMainWindowAction;
        _getSettings = getSettings ?? _settingsService.Load<Settings>;
        _notify = notify;
    }

    [RelayCommand]
    private async Task OpenImage()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*",
            Title = "选择图片"
        };

        if (dialog.ShowDialog() == true)
        {
            await LoadAndOcrAsync(dialog.FileName);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PasteImage()
    {
        var sequence = Platform.Sequence();
        return SubmitAsync(() => _imageInput.ReadClipboardAsync(sequence));
    }

    [RelayCommand]
    private async Task Screenshot()
    {
        if (_screenshotAction == null)
        {
            StatusText = "截图服务不可用";
            return;
        }

        StatusText = "拖动鼠标框选识别区域，Esc 取消";
        await _screenshotAction();
    }

    [RelayCommand]
    private async Task CopyResult()
    {
        if (!string.IsNullOrEmpty(OcrResultText))
        {
            var success = await _clipboard.CopyTextAsync(OcrResultText);
            StatusText = success ? "已复制" : "复制失败";
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (_settingsAction != null)
        {
            _settingsAction();
            return;
        }

        foreach (System.Windows.Window w in System.Windows.Application.Current.Windows)
            if (w is Views.SettingsWindow) { w.Activate(); return; }
        StatusText = "设置服务不可用";
    }

    [RelayCommand]
    private void OpenDiagnostics()
    {
        var dw = new Views.DiagnosticsWindow(Engine, _settingsService);
        dw.Show();
    }

    [RelayCommand]
    private async Task ReRecognize()
    {
        if (CurrentImage != null)
            await RecognizeCapturedImageAsync(CurrentImage);
    }

    public Task LoadAndOcrAsync(string filePath)
    {
        var sequence = Platform.Sequence();
        return SubmitAsync(async () => (await _imageInput.FromFileAsync(filePath), sequence, "图片读取失败"));
    }

    public void EnsurePreview()
    {
        if (ImagePreview == null && CurrentImage != null)
            ImagePreview = CurrentImage.Preview ?? CaptureService.CreatePreview(Platform.Preview(CurrentImage));
    }

    public Task RecognizeCapturedImageAsync(NormalizedImage image)
    {
        var sequence = Platform.Sequence();
        return SubmitAsync(() => Task.FromResult<(NormalizedImage?, uint, string?)>((image, sequence, null)));
    }

    private void Report(string message)
    {
        StatusText = message;
        _notify?.Invoke(message);
    }

    private async Task SubmitAsync(Func<Task<(NormalizedImage? Image, uint Sequence, string? Error)>> read)
    {
        using var request = new CancellationTokenSource();
        var previous = _latest;
        _latest = request;
        previous?.Cancel();
        IsBusy = true;
        StatusText = previous == null ? "正在读取图片…" : "正在等待识别最新图片…";
        var entered = false;
        try
        {
            await _inputGate.WaitAsync(request.Token);
            entered = true;
            var (image, sequence, error) = await read();
            if (request.IsCancellationRequested) return;
            if (image == null)
            {
                Report(error ?? "图片读取失败");
                return;
            }
            StatusText = "识别中…";
            HasResult = false;
            OcrResultText = OcrElapsed = string.Empty;
            CurrentImage = image;
            ImagePreview = image.Preview;
            var result = await Engine.RecognizeAsync(image);
            if (request.IsCancellationRequested) return;
            if (result == null)
            {
                Report("识别失败，请检查模型和诊断信息");
                return;
            }

            OcrResultText = result.FullText;
            OcrElapsed = $"{result.Elapsed.TotalMilliseconds:F0} ms";
            HasResult = true;
            StatusText = $"识别完成 — {result.Lines.Count} 行，{result.FullText.Length} 字符";
            var settings = _getSettings();
            if (result.FullText.Length == 0)
                Report("未识别到文字");
            else if (settings.Ocr.AutoCopy)
            {
                var copied = await _clipboard.AutoCopyAsync(result.FullText, sequence, request.Token);
                if (request.IsCancellationRequested) return;
                if (copied == PlatformStatus.Ok) StatusText += "，已复制";
                else if (copied == PlatformStatus.Changed) Report("剪贴板已更新，识别结果保留在主窗口");
                else Report("复制失败，可在主窗口重新复制");
            }
            else if (!settings.Ocr.ShowMainWindowAfterRecognition)
                Report("识别完成，可在主窗口查看结果");

            if (settings.Ocr.ShowMainWindowAfterRecognition)
                _showMainWindowAction?.Invoke();

            if (settings.Application.SaveHistory && result.FullText.Length > 0)
            {
                try { await _settingsService.SaveHistoryAsync(result.FullText); }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to save OCR history");
                    if (!request.IsCancellationRequested) Report("识别完成，历史保存失败");
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            Log.Error(ex, "OCR failed");
            Report("识别失败，请检查模型和诊断信息");
        }
        finally
        {
            if (_latest == request)
            {
                _latest = null;
                IsBusy = false;
            }
            if (entered) _inputGate.Release();
        }
    }
}
