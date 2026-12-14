using LightOCR.App.ViewModels;
using LightOCR.App.Services;
using System.Windows;

namespace LightOCR.App.Views;

public partial class DiagnosticsWindow : Window
{
    public DiagnosticsWindow(OcrCoordinator engine, SettingsService settings)
    {
        InitializeComponent();
        DataContext = new DiagnosticsViewModel(engine, settings);
    }
}
