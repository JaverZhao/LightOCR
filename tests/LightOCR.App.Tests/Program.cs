using LightOCR.App.Models;
using LightOCR.App.Interop;
using LightOCR.App.Services;
using LightOCR.App.ViewModels;
using LightOCR.App.Views;
using System.Drawing;
using System.IO;
using System.Windows.Media.Imaging;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--clipboard-smoke")) return ClipboardSmoke.Run();
        VerifyRegionCrop();
        VerifyCaptureRemainsBusyUntilRecognitionCompletes();
        VerifyLazyCapture();
        VerifyInvalidSelection();
        VerifyCoordinatorReload();
        VerifyClipboardAndStorage();
        VerifyFileDecode();
        VerifyHotkeyMessageSink();

        if (args.Contains("--desktop-smoke") || args.Contains("--overlay-smoke"))
            VerifyDesktopCapture(args.Contains("--overlay-smoke"));
        else if (args.Contains("--render-ui"))
            RenderMainWindow();

        Console.WriteLine("LightOCR.App regression checks passed.");
        return 0;
    }

    private static void VerifyCaptureRemainsBusyUntilRecognitionCompletes()
    {
        const int width = 20;
        const int height = 20;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var source = new NormalizedImage(width, height, width * 4, pixels, "capture-state-test");
        var session = new CaptureSessionService(() => source);
        var handlerStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCompletion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        session.CaptureCompleted += async _ =>
        {
            Assert(session.FullScreenImage == null, "Snapshot should be released before OCR");
            handlerStarted.TrySetResult();
            await allowCompletion.Task;
        };

        Assert(session.BeginCapture(), "Capture should begin");
        session.UpdateSelection(new Rectangle(0, 0, 10, 10));
        var completion = session.CompleteSelectionAsync();
        handlerStarted.Task.GetAwaiter().GetResult();

        Assert(session.State == CaptureState.Recognizing,
            "Capture should remain in Recognizing while OCR handler is running");
        Assert(!session.BeginCapture(), "A second capture must be rejected while recognizing");

        allowCompletion.TrySetResult();
        Assert(completion.GetAwaiter().GetResult() != null, "Capture should complete");
        Assert(session.State == CaptureState.Idle, "Capture should return to Idle after recognition");

        var failedSession = new CaptureSessionService(() => null);
        Assert(!failedSession.BeginCapture(), "Failed screen capture should be reported");
        Assert(failedSession.State == CaptureState.Idle,
            "Failed screen capture must reset so the user can retry");
    }

    internal static string TestModels()
    {
        var packaged = Path.Combine(AppContext.BaseDirectory, "models", "onnx_medium");
        return Directory.Exists(packaged) ? packaged : Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "models", "onnx_medium"));
    }

    private static void VerifyCoordinatorReload()
    {
        var modelDir = TestModels();
        Assert(Directory.Exists(modelDir), "OCR model directory should exist");

        using var coordinator = new OcrCoordinator();
        var config = new OcrConfig
        {
            CpuThreads = 1,
            ConfidenceThreshold = 0.55f
        };

        var loading = coordinator.InitializeAsync(modelDir, config);

        const int width = 64;
        const int height = 32;
        var pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        var image = new NormalizedImage(width, height, width * 4, pixels, "reload-test");
        var result = coordinator.RecognizeAsync(image).GetAwaiter().GetResult();

        loading.GetAwaiter().GetResult();
        Assert(result != null, "First request must await preload");
        coordinator.InitializeAsync(modelDir, config with { AutoCopy = false }).GetAwaiter().GetResult();
        coordinator.InitializeAsync(modelDir, config with { ConfidenceThreshold = 0.7f }).GetAwaiter().GetResult();
        Assert(coordinator.LoadCount == 1, "Changing flags or threshold should reuse the model");
        coordinator.InitializeAsync(modelDir, config with { CpuThreads = 2 }).GetAwaiter().GetResult();
        Assert(coordinator.LoadCount == 2, "Thread count must update the sessions");
        try
        {
            coordinator.InitializeAsync(Path.Combine(modelDir, "missing"), config).GetAwaiter().GetResult();
            throw new Exception("Invalid model directory was accepted");
        }
        catch (InvalidOperationException) { }
        Assert(coordinator.RecognizeAsync(image).GetAwaiter().GetResult() != null,
            "Failure must preserve the last working engine");

        using var lazy = new OcrCoordinator(TimeSpan.FromMilliseconds(150));
        lazy.ConfigureAsync(modelDir, config, load: false).GetAwaiter().GetResult();
        Assert(lazy.LoadCount == 0, "Lazy mode should not load during setup");
        var warm = lazy.WarmUpAsync();
        Assert(lazy.RecognizeAsync(image).GetAwaiter().GetResult() != null, "Concurrent warmup failed");
        warm.GetAwaiter().GetResult();
        Assert(lazy.LoadCount == 1, "Concurrent requests must share one initialization");
        Assert(SpinWait.SpinUntil(() => lazy.State == "空闲已释放", 5000), "Idle release failed");
        Assert(lazy.RecognizeAsync(image).GetAwaiter().GetResult() != null && lazy.LoadCount == 2,
            "Idle engine should automatically restart");
        Assert(result!.ImageWidth == width && result.ImageHeight == height,
            "OCR result dimensions are invalid after reload");
    }

    private static void VerifyRegionCrop()
    {
        const int width = 4;
        const int height = 3;
        const int stride = width * 4;
        var pixels = new byte[stride * height];

        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = y * stride + x * 4;
            pixels[offset] = (byte)(y * 10 + x);
            pixels[offset + 3] = 255;
        }

        var source = new NormalizedImage(width, height, stride, pixels, "crop-test");
        var crop = CaptureService.CaptureRegion(source, new Rectangle(1, 1, 2, 2));

        Assert(crop != null, "Crop should be created");
        Assert(crop!.Width == 2 && crop.Height == 2, "Crop dimensions should be 2x2");
        Assert(crop.Stride == 8 && crop.BgraBytes.Length == 16, "Crop buffer dimensions are invalid");
        Assert(crop.BgraBytes[0] == 11 && crop.BgraBytes[4] == 12, "First crop row is incorrect");
        Assert(crop.BgraBytes[8] == 21 && crop.BgraBytes[12] == 22, "Second crop row is incorrect");
        Assert(crop.Preview != null, "Crop preview should be available");

        Assert(Platform.Selection(new Rectangle(-1920,-300,4480,1740), 300,700,-300,-100)
            == new Rectangle(1620,200,600,800), "Multi-monitor selection must use physical pixels");
        var padded = new NormalizedImage(1, 2, 8, [1,2,3,4,0,0,0,0,5,6,7,8,0,0,0,0], "stride");
        var clippedPadded = CaptureService.CaptureRegion(padded, new Rectangle(-1,0,2,3), false);
        Assert(clippedPadded?.BgraBytes.SequenceEqual(new byte[]{1,2,3,4,5,6,7,8}) == true,
            "Clipping with padded stride failed");
        Assert(CaptureService.CaptureRegion(padded with { Stride = 3 }, new Rectangle(0,0,1,2)) == null,
            "Invalid source stride must not read beyond the buffer");
        var clipped = CaptureService.CaptureRegion(source, new Rectangle(3, 2, 4, 4));
        Assert(clipped?.Width == 1 && clipped.Height == 1, "Out-of-bounds crop should be clipped");
    }

    private static void VerifyLazyCapture()
    {
        const int width = 20;
        const int height = 20;
        const int stride = width * 4;
        var pixels = new byte[stride * height];
        var source = new NormalizedImage(width, height, stride, pixels, "lazy-capture-test");

        int screens = 0, regions = 0;
        var session = new CaptureSessionService(() => { screens++; return source; }, rect =>
        {
            regions++;
            Assert(rect == new Rectangle(2, 2, 10, 10), "Wrong live rectangle");
            return CaptureService.CaptureRegion(source, rect);
        });
        Assert(session.BeginCapture(false), "Lazy capture should begin without freezing");
        Assert(session.FullScreenImage == null,
            "Lazy capture should not snapshot until selection completes");

        session.UpdateSelection(new Rectangle(2, 2, 10, 10));
        var region = session.CompleteSelectionAsync().GetAwaiter().GetResult();
        Assert(screens == 0 && regions == 1, "Live capture should only read the selected rectangle");
        Assert(region != null, "Lazy capture should capture on selection completion");
        Assert(region!.Width == 10 && region.Height == 10, "Lazy capture crop size is invalid");
        Assert(session.State == CaptureState.Idle, "Lazy capture should reset to Idle");
    }

    private static void VerifyInvalidSelection()
    {
        var session = new CaptureSessionService(
            () => new NormalizedImage(20, 20, 80, new byte[1600], "test"), _ => null);
        foreach (var rect in new[] { Rectangle.Empty, new Rectangle(0, 0, 3, 3),
                     new Rectangle(0, 0, 5, 10), new Rectangle(0, 0, 8, 5) })
        {
            Assert(session.BeginCapture(), "New capture blocked");
            session.UpdateSelection(rect);
            Assert(session.CompleteSelectionAsync().GetAwaiter().GetResult() == null, "Invalid crop");
            Assert(session.State == CaptureState.Idle && session.FullScreenImage == null,
                "Invalid selection must release the screen and reset");
        }
        bool failed = false;
        session.CaptureFailed += () => failed = true;
        Assert(session.BeginCapture(false), "Live capture blocked");
        session.UpdateSelection(new Rectangle(0, 0, 10, 10));
        session.CompleteSelectionAsync().GetAwaiter().GetResult();
        Assert(failed && session.State == CaptureState.Idle, "Live failure must reset overlays");
    }

    private static void VerifyClipboardAndStorage()
    {
        int calls = 0;
        var clipboard = new ClipboardService(_ => ++calls switch
        {
            1 => false,
            2 => throw new System.Runtime.InteropServices.ExternalException(),
            _ => true
        });
        Assert(clipboard.CopyTextAsync("test").GetAwaiter().GetResult() && calls == 3,
            "Clipboard must retry both busy and failing writes");

        var dir = Directory.CreateTempSubdirectory("LightOCR-tests-");
        try
        {
            var service = new SettingsService(dir.FullName);
            var settings = new Settings { Ocr = new OcrConfig { PreloadModel = false } };
            service.Save(settings);
            Assert(!service.Load<Settings>().Ocr.PreloadModel, "Preload option must persist");
            var path = Path.Combine(dir.FullName, "history.json");
            Assert(!settings.Application.SaveHistory && !File.Exists(path), "History must default off");
            for (int i = 0; i <= 50; ++i)
                service.SaveHistoryAsync($"文字 {i}").GetAwaiter().GetResult();
            using var history = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert(history.RootElement.GetArrayLength() == 50 &&
                history.RootElement[0].GetProperty("Text").GetString() == "文字 50", "History limit");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static void VerifyFileDecode()
    {
        var dir = Directory.CreateTempSubdirectory("LightOCR-images-");
        try
        {
            var path = Path.Combine(dir.FullName, "图像.png");
            using (var bitmap = new Bitmap(800, 100))
            {
                bitmap.SetPixel(2, 1, Color.Red);
                bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            var image = new ImageInputService().FromFileAsync(path).GetAwaiter().GetResult();
            File.Delete(path);
            Assert(image?.Preview?.IsFrozen == true && image.Preview.PixelWidth == 400 &&
                image.BgraBytes[image.Stride + 10] == 255, "Detached preview and full-resolution BGRA");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static void VerifyHotkeyMessageSink()
    {
        using var hotkey = new HotkeyService();
        hotkey.Initialize();
    }

    private static void VerifyDesktopCapture(bool overlay)
    {
        var app = new System.Windows.Application
        {
            ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
        };
        using var hotkey = new HotkeyService();
        hotkey.Initialize();
        Assert(hotkey.Register("Ctrl+Alt+Shift", "F22") && !hotkey.Register("Ctrl", "V"),
            "Clipboard hotkey registration or Ctrl+V protection failed");
        using var other = new HotkeyService();
        other.Initialize();
        Assert(!other.Register("Ctrl+Alt+Shift", "F22"), "Previous shortcut should remain registered");
        hotkey.Unregister();
        Assert(other.Register("Ctrl+Alt+Shift", "F22"), "Shortcut was not released");
        other.Unregister();
        Console.WriteLine("Hotkey registration, rollback + release OK");
        var screens = ScreenTopologyService.GetAllScreens();
        Assert(screens.Length > 0 && screens.All(screen => screen.ScaleFactor > 0), "Invalid screen DPI");
        var bounds = screens.First(s => s.IsPrimary).Bounds;
        var test = new System.Windows.Window
        {
            Left = 100, Top = 100, Width = 128, Height = 96,
            ShowActivated = false, ShowInTaskbar = false, Topmost = true,
            WindowStyle = System.Windows.WindowStyle.None,
            Background = System.Windows.Media.Brushes.Lime
        };
        test.Show();
        test.UpdateLayout();
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        var center = test.PointToScreen(new System.Windows.Point(64, 48));
        var rect = new Rectangle((int)center.X, (int)center.Y, 12, 12);
        var image = CaptureService.CaptureRect(rect);
        var desktop = ScreenTopologyService.VirtualScreenBounds();
        rect.Offset(-desktop.Left, -desktop.Top);
        var live = CaptureService.CaptureSelection(rect);
        if (overlay) OverlaySmoke.Run(test, rect);
        test.Close();
        Assert(image?.Preview?.IsFrozen == true && live?.Preview == null &&
            live != null && image.BgraBytes.SequenceEqual(live.BgraBytes) &&
            image.BgraBytes[1] > 200 && image.BgraBytes[0] < 50 && image.BgraBytes[2] < 50,
            "Desktop capture did not read the green test window");
        Console.WriteLine($"Desktop capture OK on {screens.Length} screen(s), primary {bounds.Size}");
    }

    private static void RenderMainWindow()
    {
        var app = new LightOCR.App.App();
        app.InitializeComponent();
        app.ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;

        var window = CreateMainWindow();
        window.Show();
        window.UpdateLayout();
        SaveWindowRender(window, "main-window-render.png");
        window.Close();

        var wideWindow = CreateMainWindow();
        var widePixels = new byte[1600 * 300 * 4];
        for (int i = 0; i < widePixels.Length; i += 4)
        {
            widePixels[i] = 92;
            widePixels[i + 1] = 112;
            widePixels[i + 2] = 104;
            widePixels[i + 3] = 255;
        }
        var widePreview = BitmapSource.Create(
            1600, 300, 96, 96, System.Windows.Media.PixelFormats.Bgra32,
            null, widePixels, 1600 * 4);
        widePreview.Freeze();
        if (wideWindow.DataContext is MainViewModel vm)
        {
            vm.CurrentImage = new NormalizedImage(
                1600, 300, 1600 * 4, widePixels, "超宽横图 1600 × 300", widePreview);
            vm.ImagePreview = widePreview;
            vm.OcrResultText = "横图预览保持在左侧容器内，右侧识别文本区域仍然完整可用。";
            vm.HasResult = true;
        }
        wideWindow.Show();
        wideWindow.UpdateLayout();
        SaveWindowRender(wideWindow, "main-window-wide-render.png");
        wideWindow.Close();
    }

    private static MainWindow CreateMainWindow()
    {
        return new MainWindow(
            new ImageInputService(),
            new OcrCoordinator(),
            new ClipboardService(),
            () => Task.CompletedTask)
        {
            Width = 1100,
            Height = 720,
            ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000
        };
    }

    private static void SaveWindowRender(MainWindow window, string fileName)
    {
        var bitmap = new RenderTargetBitmap(
            (int)window.ActualWidth, (int)window.ActualHeight,
            96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(window);

        var output = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", fileName));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(output))
            encoder.Save(stream);

        Console.WriteLine($"Rendered UI: {output}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
