namespace LightOCR.App.Models;

public sealed record HotkeyConfig
{
    public string[] Modifiers { get; set; } = { "Alt", "Shift" };
    public string Key { get; set; } = "O";
    public static readonly HotkeyConfig Default = new();
}

public sealed record OcrConfig
{
    public bool AutoCopy { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("ShowResultWindow")]
    public bool ShowMainWindowAfterRecognition { get; set; } = false;
    public float ConfidenceThreshold { get; set; } = 0.55f;
    public int CpuThreads { get; set; } = Environment.ProcessorCount >= 12 ? 8 : Math.Min(Environment.ProcessorCount, 4);
    public bool PreloadModel { get; set; } = true;
    public bool UnloadWhenIdle { get; set; } = true;
    public static readonly OcrConfig Default = new();
}

public sealed record CaptureConfig
{
    public bool UseCompatibilityOverlay { get; set; }
    /// <summary>
    /// 按下截图快捷键时立即冻结当前屏幕，并在框选遮罩上显示冻结画面。
    /// 关闭后保持原有“实时屏幕框选”体验。
    /// </summary>
    public bool FreezeScreenOnHotkey { get; set; } = true;
    public static readonly CaptureConfig Default = new();
}


public sealed record AppConfig
{
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimized { get; set; } = false;
    public bool PortableMode { get; set; } = false;
    public bool SaveHistory { get; set; } = false;
    public static readonly AppConfig Default = new();
}

public sealed record Settings
{
    public int SchemaVersion { get; set; } = 1;
    public HotkeyConfig Hotkey { get; set; } = HotkeyConfig.Default;
    public HotkeyConfig? PasteHotkey { get; set; }
    public OcrConfig Ocr { get; set; } = OcrConfig.Default;
    public AppConfig Application { get; set; } = AppConfig.Default;
    public CaptureConfig Capture { get; set; } = CaptureConfig.Default;

    public static readonly Settings Default = new();
}
