using LightOCR.App.Interop;
using LightOCR.App.Models;
using LightOCR.App.Services;
using LightOCR.App.ViewModels;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;

// Run as a separate process. Never clear or replace the interactive user's clipboard.
internal static class ClipboardSmoke
{
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowStationW(string name, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll")]
    private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint length);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("user32.dll")]
    private static extern bool SetKeyboardState(byte[] keys);

    private static nint _station;

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static int Run()
    {
        _station = CreateWindowStationW($"LightOCR.Test.{Guid.NewGuid():N}", 0, 0x37f, 0);
        if (_station == 0 || !SetProcessWindowStation(_station))
        {
            Console.Error.WriteLine($"Cannot create isolated test station: {Marshal.GetLastWin32Error()}");
            return 1;
        }
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Test(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(60))) Environment.Exit(2);
        if (failure != null)
        {
            Console.Error.WriteLine(failure);
            return 1;
        }
        return 0;
    }

    private static void Publish(nint hwnd, params (uint Id, byte[] Bytes)[] formats)
    {
        Check(GetProcessWindowStation() == _station, "Clipboard isolation failed");
        Check(OpenClipboard(hwnd), "OpenClipboard");
        try
        {
            Check(EmptyClipboard(), "EmptyClipboard");
            foreach (var (id, bytes) in formats)
            {
                var handle = GlobalAlloc(2, (nuint)bytes.Length);
                var p = GlobalLock(handle);
                Check(p != 0, "GlobalLock");
                Marshal.Copy(bytes, 0, p, bytes.Length);
                GlobalUnlock(handle);
                Check(SetClipboardData(id, handle) != 0, "SetClipboardData");
            }
        }
        finally { CloseClipboard(); }
    }

    private static void Test()
    {
        Check(GetProcessWindowStation() == _station, "Missing test station");
        using var owner = new HwndSource(new HwndSourceParameters("Test") { WindowStyle = 0 });
        var input = new ImageInputService();
        var png = RegisterClipboardFormatW("PNG");
        var jpeg = RegisterClipboardFormatW("image/jpeg");
        var root = Environment.GetEnvironmentVariable("LIGHTOCR_TEST_ROOT")
            ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var path = Path.Combine(root, "tests/ChineseTests/ChineseTests.png");
        var bytes = File.ReadAllBytes(path);
        var fileImage = Platform.Open(path)!;
        var expected = fileImage.BgraBytes;
        var drop = new byte[20];
        drop[0] = 20;
        drop[16] = 1;
        drop = drop.Concat(System.Text.Encoding.Unicode.GetBytes(path + "\0\0")).ToArray();
        using var bitmap = new Bitmap(path);
        byte[] Encode(ImageFormat format)
        {
            using var stream = new MemoryStream();
            bitmap.Save(stream, format);
            return stream.ToArray();
        }
        var dib = Encode(ImageFormat.Bmp)[14..];
        void Verify(string name, bool lossless, params (uint Id, byte[] Data)[] data)
        {
            Publish(owner.Handle, data);
            Check(Platform.HasImage(), name + " not advertised");
            var read = input.ReadClipboardAsync(Platform.Sequence()).GetAwaiter().GetResult();
            Check(read.Image?.Width == fileImage.Width && read.Image.Height == fileImage.Height,
                name + " failed " + read.Error);
            if (lossless) Check(expected.SequenceEqual(read.Image!.BgraBytes), name + " changed pixels");
            Console.WriteLine(name + " OK");
        }
        Verify("PNG", true, (png, bytes));
        Verify("image/png", true, (RegisterClipboardFormatW("image/png"), bytes));
        Verify("FileDrop", true, (15, drop));
        Verify("DIB", true, (8, dib));
        Verify("fallback", true, (png, new byte[5]), (8, dib));
        Verify("JPEG", false, (jpeg, Encode(ImageFormat.Jpeg)));

        var clipboard = new ClipboardService();
        var old = Platform.Sequence();
        Check(clipboard.CopyTextAsync("新内容").GetAwaiter().GetResult(), "Rust text output failed");
        Check(clipboard.AutoCopyAsync("过期结果", old).GetAwaiter().GetResult() == PlatformStatus.Changed,
            "Overwrote unrelated clipboard data");
        Check(!Platform.HasImage() && System.Windows.Clipboard.GetText() == "新内容", "Lost plain text");

        var dataDir = Directory.CreateTempSubdirectory("LightOCR-paste-");
        try
        {
            using var engine = new OcrCoordinator();
            var packaged = Path.Combine(AppContext.BaseDirectory, "models/onnx_medium");
            var models = Directory.Exists(packaged) ? packaged : Path.Combine(root, "models/onnx_medium");
            engine.InitializeAsync(models).GetAwaiter().GetResult();
            var vm = new MainViewModel(input, engine, clipboard,
                settingsService: new SettingsService(dataDir.FullName));
            Publish(owner.Handle, (png, bytes));
            vm.PasteImageCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Check(vm.OcrResultText.StartsWith("一个意大利") && vm.OcrResultText == System.Windows.Clipboard.GetText(),
                "Paste command or auto-copy failed: " + vm.StatusText);
            Console.WriteLine($"Paste + OCR + Unicode auto-copy OK ({vm.OcrResultText.Length} characters)");
            TestWindow(vm, owner.Handle, png, bytes, engine);
        }
        finally { dataDir.Delete(true); }
    }

    private static void TestWindow(MainViewModel vm, nint owner, uint png, byte[] bytes, OcrCoordinator engine)
    {
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
        {
            Source = new Uri("/LightOCR;component/Resources/Styles.xaml", UriKind.Relative)
        });
        var window = new LightOCR.App.Views.MainWindow(vm);
        window.Show();
        window.ResultEditor.Focus();
        var keys = new byte[256];
        keys[0x11] = keys[0xa2] = 0x80;
        bool PressV()
        {
            Check(SetKeyboardState(keys), "SetKeyboardState");
            try
            {
                var key = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    System.Windows.PresentationSource.FromVisual(window), 0, System.Windows.Input.Key.V)
                {
                    RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent
                };
                window.ResultEditor.RaiseEvent(key);
                return key.Handled;
            }
            finally { SetKeyboardState(new byte[256]); }
        }
        Check(window.ResultEditor.IsKeyboardFocusWithin && !PressV(), "Text editing must keep Ctrl+V");
        Publish(owner, (png, bytes));
        vm.OcrResultText = "pending";
        Check(PressV(), "Image paste was not intercepted");
        WaitFor(vm.PasteImageCommand.ExecutionTask!);
        Check(vm.OcrResultText.StartsWith("一个意大利"), "Ctrl+V did not run OCR");
        Publish(owner, (png, bytes));
        var first = vm.PasteImageCommand.ExecuteAsync(null);
        var next = vm.PasteImageCommand.ExecuteAsync(null);
        var latest = vm.PasteImageCommand.ExecuteAsync(null);
        WaitFor(Task.WhenAll(first, next, latest));
        Check(!vm.IsBusy && vm.OcrResultText == System.Windows.Clipboard.GetText(), "Queue failed");
        Publish(owner, (png, bytes));
        var pending = vm.PasteImageCommand.ExecuteAsync(null);
        WaitForState(() => engine.State == "识别中");
        System.Windows.Clipboard.SetText("later copy");
        WaitFor(pending);
        Check(System.Windows.Clipboard.GetText() == "later copy", "Stale OCR replaced new content");
        window.Close();
        Console.WriteLine("Ctrl+V routing, latest input and clipboard change protection OK");
    }

    private static void WaitFor(Task task)
    {
        WaitForState(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void WaitForState(Func<bool> complete)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!complete())
        {
            if (timer.Elapsed.TotalSeconds > 30) throw new TimeoutException();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { }, System.Windows.Threading.DispatcherPriority.Background);
            Thread.Sleep(5);
        }
    }
}
