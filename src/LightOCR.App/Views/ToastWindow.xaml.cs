using System.Windows;
using System.Windows.Threading;

namespace LightOCR.App.Views;

public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _timer;

    public ToastWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _timer.Tick += (_, _) => Close();
        Closed += (_, _) => _timer.Stop();
        MouseDown += (_, _) => Close();
    }

    public void Show(string text, VerticalAlignment align = VerticalAlignment.Bottom)
    {
        ToastText.Text = text;

        Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        Left = SystemParameters.WorkArea.Right - DesiredSize.Width - 20;
        Top = align == VerticalAlignment.Bottom
            ? SystemParameters.WorkArea.Bottom - DesiredSize.Height - 20
            : SystemParameters.WorkArea.Top + 20;

        Show();
        _timer.Start();
    }
}
