using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightOCR.App.Models;
using LightOCR.App.Services;
using Serilog;
using System.Windows;

namespace LightOCR.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsService _settingsService;
    private readonly HotkeyService _hotkey;
    private readonly HotkeyService _pasteHotkey;
    [ObservableProperty]
    private string _pasteHotkeyText = "Alt + Shift + V";
    [ObservableProperty]
    private bool _enablePasteHotkey;
    private readonly Func<Settings, Task>? _settingsApplied;
    private Settings _original = Settings.Default;

    [ObservableProperty]
    private string _hotkeyText = "Alt + Shift + O";

    [ObservableProperty]
    private bool _autoCopy = true;

    [ObservableProperty]
    private bool _showMainWindowAfterRecognition;

    [ObservableProperty]
    private float _confidenceThreshold = 0.55f;

    [ObservableProperty]
    private int _cpuThreads = 4;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _startMinimized = true;

    [ObservableProperty]
    private bool _saveHistory;

    [ObservableProperty]
    private bool _preloadModel;

    [ObservableProperty]
    private bool _unloadWhenIdle;

    [ObservableProperty]
    private bool _freezeScreenOnHotkey = true;

    [ObservableProperty]
    private bool _useCompatibilityOverlay;

    [ObservableProperty]
    private string _hotkeyStatus = "";

    public SettingsViewModel(
        SettingsService settingsService,
        HotkeyService hotkey,
        HotkeyService pasteHotkey,
        Func<Settings, Task>? settingsApplied = null)
    {
        _settingsService = settingsService;
        _hotkey = hotkey;
        _pasteHotkey = pasteHotkey;
        _settingsApplied = settingsApplied;

        LoadFromSettings(_settingsService.Load<Settings>());
    }

    private void LoadFromSettings(Settings s)
    {
        _original = s;
        HotkeyText = string.Join(" + ", s.Hotkey.Modifiers) + " + " + s.Hotkey.Key;
        EnablePasteHotkey = s.PasteHotkey != null;
        PasteHotkeyText = s.PasteHotkey is { } paste
            ? string.Join(" + ", paste.Modifiers) + " + " + paste.Key : "Alt + Shift + V";
        AutoCopy = s.Ocr.AutoCopy;
        ShowMainWindowAfterRecognition = s.Ocr.ShowMainWindowAfterRecognition;
        ConfidenceThreshold = s.Ocr.ConfidenceThreshold;
        CpuThreads = s.Ocr.CpuThreads;
        StartWithWindows = s.Application.StartWithWindows;
        StartMinimized = s.Application.StartMinimized;
        SaveHistory = s.Application.SaveHistory;
        PreloadModel = s.Ocr.PreloadModel;
        UnloadWhenIdle = s.Ocr.UnloadWhenIdle;
        FreezeScreenOnHotkey = s.Capture.FreezeScreenOnHotkey;
        UseCompatibilityOverlay = s.Capture.UseCompatibilityOverlay;
    }

    public void StartHotkeyCapture()
    {
        HotkeyStatus = "按下新的快捷键组合...";
    }

    public void SetHotkey(string[] modifiers, string key, bool paste)
    {
        var mods = string.Join(" + ", modifiers);
        if (paste) PasteHotkeyText = $"{mods} + {key}";
        else HotkeyText = $"{mods} + {key}";

        HotkeyStatus = (paste ? _pasteHotkey : _hotkey).CanRegister(string.Join("+", modifiers), key)
            ? "快捷键可用"
            : "快捷键冲突，请选择其他组合";
    }

    private static HotkeyConfig Parse(string text)
    {
        var parts = text.Split(" + ", StringSplitOptions.TrimEntries);
        return new HotkeyConfig { Modifiers = parts[..^1], Key = parts[^1] };
    }

    private static bool Same(HotkeyConfig? a, HotkeyConfig? b) =>
        a == null || b == null ? a == b : a.Key == b.Key && a.Modifiers.SequenceEqual(b.Modifiers);

    private static bool Bind(HotkeyService hotkey, HotkeyConfig? config)
    {
        if (config != null) return hotkey.Register(string.Join("+", config.Modifiers), config.Key);
        hotkey.Unregister();
        return true;
    }

    [RelayCommand]
    private async Task Apply()
    {
        var s = new Settings
        {
            SchemaVersion = 1,
            Hotkey = Parse(HotkeyText),
            PasteHotkey = EnablePasteHotkey ? Parse(PasteHotkeyText) : null,
            Ocr = new OcrConfig
            {
                AutoCopy = AutoCopy,
                ShowMainWindowAfterRecognition = ShowMainWindowAfterRecognition,
                ConfidenceThreshold = ConfidenceThreshold,
                CpuThreads = CpuThreads,
                PreloadModel = PreloadModel,
                UnloadWhenIdle = UnloadWhenIdle
            },
            Application = new AppConfig
            {
                StartWithWindows = StartWithWindows,
                StartMinimized = StartMinimized,
                PortableMode = _original.Application.PortableMode,
                SaveHistory = SaveHistory,
            },
            Capture = new CaptureConfig
            {
                UseCompatibilityOverlay = UseCompatibilityOverlay,
                FreezeScreenOnHotkey = FreezeScreenOnHotkey
            }
        };

        var previous = _settingsService.Load<Settings>();
        var hotkeyChanged = !Same(previous.Hotkey, s.Hotkey);
        var pasteChanged = !Same(previous.PasteHotkey, s.PasteHotkey);
        void Rollback()
        {
            if (hotkeyChanged) _hotkey.Unregister();
            if (pasteChanged) _pasteHotkey.Unregister();
            if (hotkeyChanged) Bind(_hotkey, previous.Hotkey);
            if (pasteChanged) Bind(_pasteHotkey, previous.PasteHotkey);
        }
        if (hotkeyChanged) _hotkey.Unregister();
        if (pasteChanged) _pasteHotkey.Unregister();
        if ((hotkeyChanged && !Bind(_hotkey, s.Hotkey)) ||
            (pasteChanged && !Bind(_pasteHotkey, s.PasteHotkey)))
        {
            Rollback();
            HotkeyStatus = "快捷键冲突或不可用，设置未保存";
            return;
        }

        try
        {
            _settingsService.Save(s);
            if (_settingsApplied != null) await _settingsApplied(s);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to apply settings");
            Rollback();
            try { _settingsService.Save(previous); }
            catch (Exception restore) { Log.Error(restore, "Failed to restore settings"); }
            HotkeyStatus = "设置应用失败，请检查模型或目录权限";
            return;
        }

        if (s.Application.StartWithWindows != previous.Application.StartWithWindows)
        {
            if (s.Application.StartWithWindows) StartupService.Enable();
            else StartupService.Disable();
        }

        _original = s;
        HotkeyStatus = "已保存";
        Log.Information("Settings saved and applied");
    }

    [RelayCommand]
    private void Reset()
    {
        LoadFromSettings(Settings.Default);
        HotkeyStatus = "已恢复默认值";
    }

    [RelayCommand]
    private void Close()
    {
        foreach (Window w in App.Current.Windows)
        {
            if (w is Views.SettingsWindow)
            {
                w.Close();
                break;
            }
        }
    }
}
