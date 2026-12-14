using LightOCR.App.Interop.Win32;
using Serilog;
using LightOCR.App.Interop;
using System.Windows.Interop;
using System.Windows.Input;

namespace LightOCR.App.Services;

public sealed class HotkeyService : IDisposable
{
    private const int HotkeyId = 1;
    private HwndSource? _source;
    private readonly HwndSourceHook _wndProcHook;
    private nint _hwnd;
    private bool _registered;
    private uint _registeredModifiers;
    private uint _registeredKey;

    public event Action? HotkeyPressed;

    public HotkeyService()
    {
        // HwndSource stores hooks weakly, so keep the delegate alive for as long
        // as this service owns the message window.
        _wndProcHook = WndProc;
    }

    public void Initialize()
    {
        ReleaseSource();

        // A global hotkey only needs an HWND that can receive WM_HOTKEY. Creating a
        // hidden WPF Window for that purpose attaches a root Visual to a render
        // target, which can fail on some display/remote-session configurations.
        // This HwndSource has no RootVisual and is used solely as a message sink.
        var parameters = new HwndSourceParameters("LightOCR.HotkeyMessageWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            HwndSourceHook = _wndProcHook
        };
        _source = new HwndSource(parameters);
        _hwnd = _source.Handle;

        if (_hwnd == nint.Zero)
        {
            ReleaseSource();
            throw new InvalidOperationException("Cannot create hotkey message window");
        }
    }

    public bool Register(string modifiers, string key)
    {
        if (_hwnd == nint.Zero)
        {
            Log.Error("Cannot register hotkey before the message window is initialized");
            return false;
        }

        var hadPrevious = _registered;
        var previousModifiers = _registeredModifiers;
        var previousKey = _registeredKey;
        Unregister();

        if (!TryParseHotkey(modifiers, key, out var mod, out var vk))
        {
            Log.Error("Invalid hotkey: {Mod}+{Key}", modifiers, key);
            RestorePreviousHotkey(hadPrevious, previousModifiers, previousKey);
            return false;
        }

        var err = Platform.Hotkey(_hwnd, HotkeyId, mod, vk);
        if (err != 0)
        {
            Log.Error("RegisterHotKey failed, error={Err}, mod={Mod}, key={Key}", err, mod, key);
            RestorePreviousHotkey(hadPrevious, previousModifiers, previousKey);
            return false;
        }

        _registered = true;
        _registeredModifiers = mod;
        _registeredKey = vk;
        Log.Information("Hotkey registered: {Mod}+{Key}", modifiers, key);
        return true;
    }

    public bool CanRegister(string modifiers, string key)
    {
        if (_hwnd == nint.Zero)
            return false;

        var hadPrevious = _registered;
        var previousModifiers = _registeredModifiers;
        var previousKey = _registeredKey;
        Unregister();

        var registeredCandidate = false;
        try
        {
            if (!TryParseHotkey(modifiers, key, out var mod, out var vk))
                return false;

            var err = Platform.Hotkey(_hwnd, HotkeyId, mod, vk);
            registeredCandidate = err == 0;
            if (!registeredCandidate)
            {
                Log.Warning("Hotkey availability check failed, error={Err}, mod={Mod}, key={Key}",
                    err, mod, key);
            }

            return registeredCandidate;
        }
        finally
        {
            if (registeredCandidate)
                Platform.Hotkey(_hwnd, HotkeyId, 0, 0);

            RestorePreviousHotkey(hadPrevious, previousModifiers, previousKey);
        }
    }

    public void Unregister()
    {
        if (_registered)
        {
            Platform.Hotkey(_hwnd, HotkeyId, 0, 0);
            _registered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == User32.WM_HOTKEY && wParam == (IntPtr)HotkeyId)
        {
            HotkeyPressed?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private static bool TryParseHotkey(string modifiers, string key, out uint mod, out uint vk)
    {
        mod = 0;
        vk = 0;

        foreach (var m in modifiers.Split(
            '+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parsed = m.ToLowerInvariant() switch
            {
                "alt" => User32.MOD_ALT,
                "ctrl" or "control" => User32.MOD_CONTROL,
                "shift" => User32.MOD_SHIFT,
                "win" => User32.MOD_WIN,
                _ => 0
            };
            if (parsed == 0)
                return false;

            mod |= (uint)parsed;
        }

        if (!Enum.TryParse<Key>(key, true, out var parsedKey) || !IsUsableMainKey(parsedKey))
            return false;

        vk = (uint)KeyInterop.VirtualKeyFromKey(parsedKey);
        return mod != 0 && vk != 0 && !(parsedKey == Key.V && mod == User32.MOD_CONTROL);
    }

    private static bool IsUsableMainKey(Key key)
    {
        return key is not (Key.None or
            Key.System or Key.ImeProcessed or Key.DeadCharProcessed or
            Key.LeftAlt or Key.RightAlt or
            Key.LeftCtrl or Key.RightCtrl or
            Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin);
    }

    private void RestorePreviousHotkey(bool hadPrevious, uint previousModifiers, uint previousKey)
    {
        if (!hadPrevious)
            return;

        var err = Platform.Hotkey(_hwnd, HotkeyId, previousModifiers, previousKey);
        if (err == 0)
        {
            _registered = true;
            _registeredModifiers = previousModifiers;
            _registeredKey = previousKey;
            Log.Warning("Restored previous hotkey");
        }
        else
        {
            Log.Error("Failed to restore previous hotkey, error={Err}", err);
        }
    }

    public void Dispose()
    {
        ReleaseSource();
    }

    private void ReleaseSource()
    {
        Unregister();
        if (_source != null)
        {
            _source.Dispose();
            _source = null;
        }

        _hwnd = nint.Zero;
    }
}
