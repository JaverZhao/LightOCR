using LightOCR.App.Interop;
using LightOCR.App.Models;
using Serilog;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Text.Json;
using System.Threading.Channels;

namespace LightOCR.App.Services;

// Creation, configuration, inference and disposal all run on the single reader.
// A first screenshot can therefore queue behind preload without blocking the UI.
public sealed class OcrCoordinator : ObservableObject, IDisposable
{
    private readonly Channel<Action> _jobs = Channel.CreateBounded<Action>(
        new BoundedChannelOptions(1) { SingleReader = true });
    private readonly Task _worker;
    private readonly TimeSpan _idleTimeout;
    private OcrEngine? _engine;
    private OcrConfig _options = new();
    private string? _modelDir;
    private string _state = "按需加载";
    public string State { get => _state; private set => SetProperty(ref _state, value); }
    internal int LoadCount { get; private set; }

    public OcrCoordinator() : this(TimeSpan.FromMinutes(10)) { }

    internal OcrCoordinator(TimeSpan idleTimeout)
    {
        _idleTimeout = idleTimeout;
        _worker = Task.Run(ProcessQueueAsync);
    }

    public Task InitializeAsync(string modelDir, OcrConfig? settings = null) =>
        ConfigureAsync(modelDir, settings ?? new OcrConfig(), load: true);

    public Task ConfigureAsync(string modelDir, OcrConfig settings, bool load)
    {
        var next = settings with
        {
            CpuThreads = Math.Clamp(settings.CpuThreads, 1, 16),
            ConfidenceThreshold = Math.Clamp(settings.ConfidenceThreshold, 0, 1)
        };
        return Enqueue(() =>
        {
            bool replace = _modelDir != modelDir || _options.CpuThreads != next.CpuThreads;
            if (_engine == null || !replace)
            {
                if (_engine != null && next.ConfidenceThreshold != _options.ConfidenceThreshold &&
                    NativeOcrMethods.lightocr_set_confidence_threshold(
                        _engine.Handle, next.ConfidenceThreshold) != 0)
                    throw new InvalidOperationException("无法更新识别阈值");
                _modelDir = modelDir;
                _options = next;
                if (load) EnsureLoaded();
            }
            else
            {
                // Only commit a new configuration after its sessions are usable.
                LoadEngine(modelDir, next);
                _modelDir = modelDir;
                _options = next;
            }
            return true;
        });
    }

    private void EnsureLoaded()
    {
        if (_engine == null)
            LoadEngine(_modelDir ?? throw new InvalidOperationException("未配置模型目录"), _options);
    }

    public Task WarmUpAsync() => Enqueue(() => { EnsureLoaded(); return true; });

    private void LoadEngine(string modelDir, OcrConfig settings)
    {
        State = "模型加载中";
        try
        {
            bool nested = File.Exists(Path.Combine(modelDir, "det", "inference.onnx"));
            var config = new
            {
                modelDir = modelDir.Replace('\\', '/'),
                detModelOnnx = nested ? "det/inference.onnx" : "det_inference.onnx",
                recModelOnnx = nested ? "rec/inference.onnx" : "rec_inference.onnx",
                dictPath = "ppocrv6_dict.txt",
                cpuThreads = settings.CpuThreads,
                confidenceThreshold = settings.ConfidenceThreshold,
                detLimitSideLen = 960,
                detThreshold = 0.2f,
                detBoxThreshold = 0.45f,
                detUnclipRatio = 1.4f,
                detMaxCandidates = 3000
            };
            var json = JsonSerializer.Serialize(config, new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            var replacement = new OcrEngine();
            try { replacement.Create(json); }
            catch { replacement.Dispose(); throw; }
            _engine?.Dispose();
            _engine = replacement;
            LoadCount++;
            State = "模型就绪";
        }
        catch
        {
            State = _engine == null ? "模型加载失败" : "重载失败，使用原模型";
            throw;
        }
    }

    public Task<OcrDocumentResult?> RecognizeAsync(NormalizedImage image) => Enqueue(() =>
    {
        EnsureLoaded();
        var sw = Stopwatch.StartNew();
        State = "识别中";
        try
        {
            var result = RunOcr(image);
            return result is null ? null : result with { Elapsed = sw.Elapsed };
        }
        finally { State = "模型就绪"; }
    });

    private async Task<T> Enqueue<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _jobs.Writer.WriteAsync(() =>
        {
            try { completion.SetResult(work()); }
            catch (Exception ex) { completion.SetException(ex); }
        }).ConfigureAwait(false);
        return await completion.Task.ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            while (true)
            {
                using var timeout = _engine != null && _options.UnloadWhenIdle
                    ? new CancellationTokenSource(_idleTimeout) : null;
                try
                {
                    if (!await _jobs.Reader.WaitToReadAsync(timeout?.Token ?? default).ConfigureAwait(false))
                        break;
                }
                catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true)
                {
                    if (!_jobs.Reader.TryPeek(out _))
                    {
                        _engine?.Dispose();
                        _engine = null;
                        State = "空闲已释放";
                    }
                    continue;
                }
                if (_jobs.Reader.TryRead(out var run))
                {
                    run();
                    // The async worker can stay suspended for minutes. Drop the image closure now.
                    run = null;
                }
            }
        }
        finally { _engine?.Dispose(); }
    }

    private unsafe OcrDocumentResult? RunOcr(NormalizedImage image)
    {
        if (image.Width <= 0 || image.Height <= 0 || image.Stride < (long)image.Width * 4 ||
            image.BgraBytes.LongLength < (long)image.Stride * image.Height)
            throw new ArgumentException("图片像素缓冲区不完整", nameof(image));

        fixed (byte* ptr = image.BgraBytes)
        {
            var resultBuf = default(NativeBuffer);
            var errorBuf = default(NativeBuffer);

            try
            {
                int rc = NativeOcrMethods.lightocr_recognize_bgra(
                    _engine?.Handle ?? IntPtr.Zero,
                    (IntPtr)ptr,
                    image.Width,
                    image.Height,
                    image.Stride,
                    out resultBuf,
                    out errorBuf);

                if (rc != 0)
                {
                    var errMsg = NativeOcrMethods.ReadNativeBuffer(errorBuf);
                    Log.Error("OCR native error ({Code}): {Msg}", rc, errMsg);
                    return null;
                }

                var json = NativeOcrMethods.ReadNativeBuffer(resultBuf);
                return ParseResult(json, image);
            }
            finally
            {
                if (resultBuf.Data != IntPtr.Zero)
                    NativeOcrMethods.lightocr_free_buffer(resultBuf);
                if (errorBuf.Data != IntPtr.Zero)
                    NativeOcrMethods.lightocr_free_buffer(errorBuf);
            }
        }
    }

    private static OcrDocumentResult? ParseResult(string json, NormalizedImage image)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var fullText = root.GetProperty("fullText").GetString() ?? "";
            var lines = new List<OcrLineResult>();

            foreach (var line in root.GetProperty("lines").EnumerateArray())
            {
                var polygon = new List<int[]>();
                foreach (var pt in line.GetProperty("polygon").EnumerateArray())
                {
                    polygon.Add(new[] { pt[0].GetInt32(), pt[1].GetInt32() });
                }

                lines.Add(new OcrLineResult(
                    line.GetProperty("order").GetInt32(),
                    line.GetProperty("text").GetString() ?? "",
                    line.GetProperty("confidence").GetSingle(),
                    polygon.ToArray()));
            }

            return new OcrDocumentResult(fullText, lines, TimeSpan.Zero,
                image.Width, image.Height);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to parse OCR result JSON");
            return null;
        }
    }

    public void Dispose()
    {
        _jobs.Writer.TryComplete();
        _worker.GetAwaiter().GetResult();
    }
}
