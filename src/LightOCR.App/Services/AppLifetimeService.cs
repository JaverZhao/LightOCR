using LightOCR.App.Infrastructure;
using LightOCR.App.Interop;
using LightOCR.App.Models;
using LightOCR.App.Views;
using Serilog;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace LightOCR.App.Services;

public sealed class AppLifetimeService : IDisposable
{
    private readonly SingleInstanceGuard _guard = new();
    private readonly TrayService _tray = new();
    private readonly SettingsService _settingsService = new();
    private readonly OcrCoordinator _ocr = new();
    private readonly ClipboardService _clipboard = new();
    private readonly ImageInputService _imageInput = new();
    private readonly HotkeyService _hotkey = new();
    private readonly HotkeyService _pasteHotkey = new();
    private readonly CaptureSessionService _captureSession = new();
    private Settings _settings = Settings.Default;
    private ToastWindow? _currentToast;
    private bool _disposed;
    private bool _preparing;
    private readonly CancellationTokenSource _shutdown = new();
    private bool _restoreMain;
    private readonly List<Window> _hiddenWindows = new();
    private readonly ViewModels.MainViewModel _model;

    public AppLifetimeService()
    {
        _model = new ViewModels.MainViewModel(_imageInput, _ocr, _clipboard, BeginScreenshot,
            _settingsService, OnShowSettings, OnShowWindow, () => _settings,
            text => { if (_mainWindow?.IsVisible != true && !_disposed) ShowToast(text); });
        _captureSession.CaptureFailed += OnCaptureFailed;
        _captureSession.CaptureCompleted += OnCaptureCompleted;
        _captureSession.CaptureCancelled += OnCaptureCancelled;
    }

    public TrayService Tray => _tray;
    public OcrCoordinator Ocr => _ocr;
    public ClipboardService Clipboard => _clipboard;
    public ImageInputService ImageInput => _imageInput;
    public HotkeyService Hotkey => _hotkey;
    public CaptureSessionService CaptureSession => _captureSession;
    public Settings Settings => _settings;

    public Task StartAsync(string[] args)
    {
        var sw = Stopwatch.StartNew();
        InitializeLogging();
        Log.Information("LightOCR starting");

        if (!_guard.IsFirstInstance)
        {
            _guard.TryActivateFirstInstance(args);
            Environment.Exit(0);
            return Task.CompletedTask;
        }
        Log.Debug("Single instance OK");

        _guard.StartIpcServer(OnIpcMessage);
        Log.Debug("IPC server started");

        _settings = _settingsService.Load<Settings>();
        Log.Debug("Settings loaded");

        _tray.Initialize();
        _tray.ScreenshotRequested += () => _ = BeginScreenshot();
        _tray.PasteRequested += PasteFromTray;
        _tray.OpenImageRequested += () => _ = OnOpenImage();
        _tray.ShowWindowRequested += OnShowWindow;
        _tray.SettingsRequested += OnShowSettings;
        _tray.ExitRequested += OnExit;

        _ = InitializeOcrAsync();

        RegisterGlobalHotkey();

        if (args.Length > 0 && File.Exists(args[0]))
            _ = OpenImageAsync(args[0]);
        else if (!_settings.Application.StartMinimized && !args.Contains("--background"))
            OnShowWindow();

        sw.Stop();
        Log.Information("Startup in {Ms}ms", sw.ElapsedMilliseconds);
        return Task.CompletedTask;
    }

    private void RegisterGlobalHotkey()
    {
        try
        {
            _hotkey.Initialize();
            _hotkey.HotkeyPressed += () => _ = BeginScreenshot();

            _pasteHotkey.Initialize();
            _pasteHotkey.HotkeyPressed += PasteFromTray;
            var hk = _settings.Hotkey;
            if (!_hotkey.Register(string.Join("+", hk.Modifiers), hk.Key))
            {
                Log.Warning("Hotkey registration failed");
                ShowToast("截图快捷键已被占用，请在设置中更换");
            }
            if (_settings.PasteHotkey is { } paste &&
                !_pasteHotkey.Register(string.Join("+", paste.Modifiers), paste.Key))
                ShowToast("剪贴板识别快捷键不可用，请在设置中更换");
        }
        catch (Exception ex)
        {
            // A global shortcut is optional. Keep the tray and main window usable
            // even if Windows cannot create the message sink on this machine.
            Log.Error(ex, "Hotkey initialization failed; continuing without a global hotkey");
        }
    }

    private void PasteFromTray()
    {
        if (!_preparing && _captureSession.State == CaptureState.Idle)
            _model.PasteImageCommand.Execute(null);
    }

    private async Task InitializeOcrAsync()
    {
        try
        {
            await _ocr.ConfigureAsync(ResolveModelDir(), _settings.Ocr, _settings.Ocr.PreloadModel);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "OCR init failed");
            if (!_disposed) ShowToast("OCR 模型加载失败，请查看诊断信息");
        }
    }

    internal static string ResolveModelDir()
    {
        var packaged = Path.Combine(AppContext.BaseDirectory, "models", "onnx_medium");
        if (Directory.Exists(packaged)) return packaged;
        var dev = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            @"..\..\..\..\..\..\models\onnx_medium"));
        return Directory.Exists(dev) ? dev : packaged;
    }

    private async Task WarmUpAsync()
    {
        try { await _ocr.WarmUpAsync(); }
        catch (Exception ex) { Log.Warning(ex, "Capture warm-up failed"); }
    }

    private async Task BeginScreenshot()
    {
        if (_preparing || _captureSession.State != CaptureState.Idle || _model.IsBusy)
        {
            ShowToast("已有截图或识别任务进行中");
            return;
        }

        _preparing = true;
        try
        {
            _ = WarmUpAsync();
            _restoreMain = _mainWindow?.IsVisible == true;
            bool hidden = false;
            foreach (var window in App.Current.Windows.OfType<Window>().Where(w => w.IsVisible).ToArray())
            {
                if (window != _mainWindow && window is not ToastWindow)
                    _hiddenWindows.Add(window);
                window.Hide();
                hidden = true;
            }
            if (hidden) await CaptureService.WaitForDesktopAsync();
            if (_disposed) return;
            var freeze = _settings.Capture.FreezeScreenOnHotkey;
            if (!_settings.Capture.UseCompatibilityOverlay)
            {
                var (status, image) = await Platform.SelectAsync(freeze, _shutdown.Token);
                if (_disposed) return;
                if (status == PlatformStatus.Cancelled)
                {
                    OnCaptureCancelled();
                    return;
                }
                if (status == PlatformStatus.Ok && image != null)
                {
                    await OnCaptureCompleted(image);
                    return;
                }
                if (status != PlatformStatus.OverlayUnavailable)
                {
                    Log.Warning("Native capture failed: {Status}", status);
                    OnCaptureFailed();
                    return;
                }
                Log.Warning("Native overlay unavailable, using WPF selection");
                await CaptureService.WaitForDesktopAsync();
                if (_disposed) return;
            }
            if (!_captureSession.BeginCapture(freeze))
            {
                OnCaptureFailed();
                return;
            }
            var bounds = ScreenTopologyService.VirtualScreenBounds();
            foreach (var screen in ScreenTopologyService.GetAllScreens())
                new CaptureOverlayWindow(_captureSession, screen.Bounds, bounds,
                    screen.ScaleFactor, freeze).Show();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Screenshot failed");
            _captureSession.Reset();
            OnCaptureFailed();
        }
        finally { _preparing = false; }
    }

    private Task OnCaptureCompleted(NormalizedImage image)
    {
        FinishCapture(restoreMain: false);
        return _model.RecognizeCapturedImageAsync(image);
    }

    private void OnCaptureCancelled()
    {
        FinishCapture(restoreMain: true);
        _model.StatusText = "已取消截图";
    }

    private void OnCaptureFailed()
    {
        FinishCapture(restoreMain: true);
        ShowToast("截图失败，请重试");
    }

    private void FinishCapture(bool restoreMain)
    {
        foreach (var overlay in App.Current.Windows.OfType<CaptureOverlayWindow>().ToArray())
            overlay.Close();
        if (_disposed) return;
        if (restoreMain && _restoreMain) OnShowWindow();
        foreach (var window in _hiddenWindows)
            if (App.Current.Windows.Cast<Window>().Contains(window)) window.Show();
        _hiddenWindows.Clear();
    }

    public void ShowToast(string text)
    {
        try { _currentToast?.Close(); } catch { }
        _currentToast = new ToastWindow();
        _currentToast.Show(text);
    }

    private void OnIpcMessage(string[] args)
    {
        if (args.Length > 0 && File.Exists(args[0]))
            _ = OpenImageAsync(args[0]);
        else
            OnShowWindow();
    }

    private async Task OnOpenImage()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*"
        };
        if (dialog.ShowDialog() == true)
            await OpenImageAsync(dialog.FileName);
    }

    private async Task OpenImageAsync(string path)
    {
        OnShowWindow();
        await _model.LoadAndOcrAsync(path);
    }

    private Views.MainWindow? _mainWindow;

    private void OnShowWindow()
    {
        if (!EnsureMainWindow())
            return;

        _model.EnsurePreview();
        _mainWindow!.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private bool EnsureMainWindow()
    {
        if (_mainWindow != null)
            return true;

        Log.Debug("Creating main window");
        try
        {
            _mainWindow = new Views.MainWindow(_model);
            _mainWindow.Closed += (_, _) =>
            {
                _mainWindow = null;
                _model.ImagePreview = null;
            };
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to create main window");
            return false;
        }
    }

    private void OnShowSettings()
    {
        foreach (Window w in App.Current.Windows)
            if (w is SettingsWindow) { w.Activate(); return; }

        var sw = new SettingsWindow(_settingsService, _hotkey, _pasteHotkey, OnSettingsAppliedAsync);
        sw.Show();
    }

    private async Task OnSettingsAppliedAsync(Settings settings)
    {
        var previous = _settings.Ocr;
        var next = settings.Ocr;
        if (previous.CpuThreads != next.CpuThreads ||
            previous.ConfidenceThreshold != next.ConfidenceThreshold ||
            previous.UnloadWhenIdle != next.UnloadWhenIdle ||
            previous.PreloadModel != next.PreloadModel)
        {
            await _ocr.ConfigureAsync(ResolveModelDir(), next, !previous.PreloadModel && next.PreloadModel);
        }
        _settings = settings;
    }

    private void OnExit()
    {
        App.Current.Shutdown();
    }

    public Task StopAsync()
    {
        Dispose();
        return Task.CompletedTask;
    }

    private void InitializeLogging()
    {
        var appData = Path.Combine(_settingsService.DataDirectory, "logs");
        Directory.CreateDirectory(appData);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(appData, "lightocr-.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                flushToDiskInterval: TimeSpan.FromSeconds(1))
            .CreateLogger();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        _shutdown.Dispose();
        _captureSession.Reset();
        _captureSession.CaptureFailed -= OnCaptureFailed;
        _captureSession.CaptureCompleted -= OnCaptureCompleted;
        _captureSession.CaptureCancelled -= OnCaptureCancelled;
        _pasteHotkey.Dispose();
        _hotkey.Dispose(); _ocr.Dispose(); _tray.Dispose(); _guard.Dispose();
    }
}
