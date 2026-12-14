using LightOCR.App.Interop.Win32;
using System.Windows.Interop;
using LightOCR.App.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace LightOCR.App.Views;

public partial class CaptureOverlayWindow : Window
{
    private readonly CaptureSessionService _session;
    private readonly bool _freezeScreen;
    private System.Windows.Point _startPoint;
    private bool _isDragging;
    private System.Drawing.Point _physicalStart;
    private readonly System.Drawing.Rectangle _screenBounds;
    private readonly System.Drawing.Rectangle _virtualBounds;
    private readonly double _scaleFactor;

    public CaptureOverlayWindow(CaptureSessionService session,
        System.Drawing.Rectangle screenBounds,
        System.Drawing.Rectangle virtualBounds,
        double scaleFactor,
        bool freezeScreen = false)
    {
        InitializeComponent();

        _session = session;
        _freezeScreen = freezeScreen;
        _screenBounds = screenBounds;
        _virtualBounds = virtualBounds;
        _scaleFactor = scaleFactor;

        Left = screenBounds.X / scaleFactor;
        Top = screenBounds.Y / scaleFactor;
        Width = screenBounds.Width / scaleFactor;
        Height = screenBounds.Height / scaleFactor;

        DimmingRect.Width = Width;
        DimmingRect.Height = Height;
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        KeyDown += OnKeyDown;
        SourceInitialized += (_, _) =>
        {
            // WPF Left/Top are DIPs. The virtual desktop origin and extent are physical pixels.
            User32.SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero,
                screenBounds.X, screenBounds.Y, screenBounds.Width, screenBounds.Height, 0x0014);
        };
        Loaded += (_, _) =>
        {
            DimmingRect.Width = ActualWidth;
            DimmingRect.Height = ActualHeight;
            Activate();
            Focus();
        };
        Closed += (_, _) =>
        {
            FrozenImage.Source = null;
            if (_session.State is CaptureState.Selecting or CaptureState.Selected)
                _session.CancelCapture();
        };

        if (freezeScreen)
            ShowFrozenBackground();
    }

    private void ShowFrozenBackground()
    {
        if (_session.FullScreenImage?.Preview is not { } preview)
            return;

        FrozenImage.Source = preview;
        FrozenImage.Width = _virtualBounds.Width / _scaleFactor;
        FrozenImage.Height = _virtualBounds.Height / _scaleFactor;
        Canvas.SetLeft(FrozenImage, (_virtualBounds.X - _screenBounds.X) / _scaleFactor);
        Canvas.SetTop(FrozenImage, (_virtualBounds.Y - _screenBounds.Y) / _scaleFactor);
        FrozenImage.Visibility = Visibility.Visible;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Right)
        {
            _session.CancelCapture();
            return;
        }
        if (e.ChangedButton != MouseButton.Left || !User32.GetCursorPos(out _physicalStart)) return;
        _startPoint = e.GetPosition(this);
        _isDragging = true;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, WpfMouseEventArgs e)
    {
        if (!_isDragging) return;

        var current = e.GetPosition(this);
        double x = Math.Min(_startPoint.X, current.X);
        double y = Math.Min(_startPoint.Y, current.Y);
        double w = Math.Abs(current.X - _startPoint.X);
        double h = Math.Abs(current.Y - _startPoint.Y);

        SelectionRect.Visibility = Visibility.Visible;
        SelectionRect.Margin = new Thickness(x, y, 0, 0);
        SelectionRect.Width = w;
        SelectionRect.Height = h;

        SizeText.Visibility = Visibility.Visible;
        SizeText.Margin = new Thickness(x, y - 22, 0, 0);
        SizeText.Text = $"{w * _scaleFactor:F0} × {h * _scaleFactor:F0}";
    }

    private async void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();

        if (!User32.GetCursorPos(out var end))
        {
            _session.CancelCapture();
            return;
        }

        var rect = System.Drawing.Rectangle.FromLTRB(
            Math.Min(_physicalStart.X, end.X), Math.Min(_physicalStart.Y, end.Y),
            Math.Max(_physicalStart.X, end.X), Math.Max(_physicalStart.Y, end.Y));
        rect.Intersect(_virtualBounds);
        rect.Offset(-_virtualBounds.Left, -_virtualBounds.Top);
        _session.UpdateSelection(rect);

        if (!_freezeScreen && _session.State == CaptureState.Selected)
        {
            foreach (var overlay in App.Current.Windows.OfType<CaptureOverlayWindow>().ToArray())
                overlay.Hide();
            await CaptureService.WaitForDesktopAsync();
        }
        await _session.CompleteSelectionAsync();
    }

    private void OnKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _session.CancelCapture();
        }
    }
}
