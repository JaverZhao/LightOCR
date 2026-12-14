using LightOCR.App.Interop;
using LightOCR.App.Services;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Threading;

internal static class OverlaySmoke
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint parent, nint after, string cls, string title);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wp, nint lp);
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(nint process, uint flags);

    private static nint FindOwnWindow(string title)
    {
        nint hwnd = 0;
        while ((hwnd = FindWindowExW(0, hwnd, "LightOCR.Selection.2", title)) != 0)
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == Environment.ProcessId && IsWindowVisible(hwnd)) return hwnd;
        }
        return 0;
    }

    private static void PumpUntil(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds > 4000) throw new TimeoutException("Native selection timed out");
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    private static void WaitForFrame()
    {
        var sw = Stopwatch.StartNew();
        PumpUntil(() => sw.ElapsedMilliseconds >= 110);
    }

    public static void Run(System.Windows.Window test, Rectangle relative)
    {
        using var process = Process.GetCurrentProcess();
        static nint Pack(int x, int y) => (nint)((y << 16) | (x & 0xffff));

        foreach (var mode in new[] { "freeze", "live", "esc", "right", "tiny", "stop", "freeze", "ocr" })
        {
            test.Background = System.Windows.Media.Brushes.Lime;
            const string text = "中文截图测试";
            if (mode == "ocr")
            {
                test.Background = System.Windows.Media.Brushes.White;
                test.Width = 380;
                test.Height = 110;
                test.Content = new System.Windows.Controls.TextBlock
                {
                    Text = text, FontSize = 42, FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei"),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center,
                    Foreground = System.Windows.Media.Brushes.Black
                };
                test.UpdateLayout();
                var a = test.PointToScreen(new System.Windows.Point(8, 8));
                var b = test.PointToScreen(new System.Windows.Point(372, 102));
                var bounds = Platform.Bounds();
                relative = Platform.Selection(bounds, (int)a.X, (int)a.Y, (int)b.X, (int)b.Y);
            }
            var start = Pack(relative.Right, relative.Bottom);
            var end = Pack(relative.Left, relative.Top);
            WaitForFrame();
            bool frozen = mode is "freeze" or "ocr";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var task = Platform.SelectAsync(frozen, cts.Token);
            try
            {
                nint hwnd = 0;
                PumpUntil(() => (hwnd = FindOwnWindow("LightOCR.Select")) != 0 || task.IsCompleted);
                if (hwnd == 0) throw new Exception("Overlay failed to open: " + task.Result.Status);
                void Post(uint msg, nint wp = 0, nint lp = 0)
                {
                    if (!PostMessageW(hwnd, msg, wp, lp)) throw new Exception("Failed to post window message");
                }
                if (mode == "stop") cts.Cancel();
                else if (mode == "right") Post(0x204);
                else
                {
                    Post(0x201, 1, start);
                    Post(0x200, 1, end);
                    if (mode == "esc") Post(0x100, 0x1b);
                    else
                    {
                        test.Background = System.Windows.Media.Brushes.Red;
                        WaitForFrame();
                        Post(0x202, 0, mode == "tiny" ? start : end);
                    }
                }
                PumpUntil(() => task.IsCompleted);
                var (status, image) = task.GetAwaiter().GetResult();
                if (FindOwnWindow("LightOCR.Select") != 0 || FindOwnWindow("LightOCR.Frozen") != 0)
                    throw new Exception("Overlay still visible");
                if (mode == "ocr")
                {
                    if (image == null || status != PlatformStatus.Ok) throw new Exception("No OCR input");
                    using var engine = new OcrCoordinator();
                    engine.InitializeAsync(Program.TestModels()).GetAwaiter().GetResult();
                    var result = engine.RecognizeAsync(image).GetAwaiter().GetResult();
                    if (result?.FullText.Trim() != text) throw new Exception("Unexpected screen OCR text");
                    Console.WriteLine($"Selected screen text verified: {text}");
                }
                else if (frozen || mode == "live")
                {
                    if (status != PlatformStatus.Ok || image == null ||
                        image.Width != relative.Width || image.Height != relative.Height)
                        throw new Exception($"Invalid {mode} selection: {status}, {image?.Width}x{image?.Height}");
                    for (int i = 0; i < image.BgraBytes.Length; i += 4)
                    {
                        var b = image.BgraBytes;
                        if (b[i] > 50 || b[i + (frozen ? 1 : 2)] < 200 || b[i + (frozen ? 2 : 1)] > 50)
                            throw new Exception($"{mode} pixel mismatch at {i}: {b[i]}, {b[i+1]}, {b[i+2]}");
                    }
                }
                else if (status != PlatformStatus.Cancelled || image != null)
                    throw new Exception($"Cancellation failed: {mode}, {status}");
                Console.WriteLine($"Overlay {mode} OK, GDI handles {GetGuiResources(process.Handle, 0)}");
            }
            finally { cts.Cancel(); }
        }
    }
}
