using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightOCR.App.Services;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace LightOCR.App.ViewModels;

public partial class DiagnosticsViewModel : ObservableObject
{
    public string AppVersion { get; }
    public string NativeApiVersion { get; }
    public OcrCoordinator Engine { get; }
    private readonly string _dataDir;
    public string OsVersion { get; }
    public string CpuArchitecture { get; }
    public string DpiMode { get; }
    public string Screens { get; }
    public string DetModel { get; }
    public string RecModel { get; }
    public string ModelDir { get; }
    public string OnnxRuntimeVersion { get; }
    public string NativeLibPath { get; }

    public DiagnosticsViewModel(OcrCoordinator engine, SettingsService settings)
    {
        var asm = typeof(DiagnosticsViewModel).Assembly.GetName();
        AppVersion = $"应用版本：{asm.Version}";

        int apiVer = 0;
        try
        {
            apiVer = Interop.NativeOcrMethods.lightocr_get_api_version();
        }
        catch { }
        NativeApiVersion = $"原生 API 版本：{apiVer}";
        Engine = engine;
        _dataDir = settings.DataDirectory;

        OsVersion = $"操作系统：{RuntimeInformation.OSDescription}";
        CpuArchitecture = $"CPU 架构：{RuntimeInformation.ProcessArchitecture}";
        DpiMode = "DPI 模式：PerMonitorV2";

        var screenCount = System.Windows.Forms.Screen.AllScreens.Length;
        Screens = $"显示器：{screenCount} 个";

        var baseDir = AppContext.BaseDirectory;
        var modelDir = AppLifetimeService.ResolveModelDir();
        ModelDir = $"模型目录：{modelDir}";
        DetModel = $"检测模型：PP-OCRv6_medium_det (ONNX)";
        RecModel = $"识别模型：PP-OCRv6_medium_rec (ONNX)";

        OnnxRuntimeVersion = "推理引擎：ONNX Runtime 1.21.0";

        var nativePath = Path.Combine(baseDir, "LightOCR.Native.dll");
        NativeLibPath = $"原生 DLL：{(File.Exists(nativePath) ? "存在" : "未找到")}";
    }

    [RelayCommand]
    private void OpenLogDir()
    {
        var logDir = Path.Combine(_dataDir, "logs");
        if (Directory.Exists(logDir))
        {
            Process.Start("explorer.exe", logDir);
        }
    }
}
