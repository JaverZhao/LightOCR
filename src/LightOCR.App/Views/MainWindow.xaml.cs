using LightOCR.App.Interop;
using LightOCR.App.Services;
using LightOCR.App.ViewModels;
using System.Windows;
using System.Windows.Input;

namespace LightOCR.App.Views;

public partial class MainWindow : Window
{
    public MainWindow(
        ImageInputService imageInput,
        OcrCoordinator ocrCoordinator,
        ClipboardService clipboard,
        Func<Task> screenshotAction,
        SettingsService? settingsService = null,
        Action? settingsAction = null,
        Action? showMainWindowAction = null)
        : this(new MainViewModel(imageInput, ocrCoordinator, clipboard, screenshotAction,
            settingsService, settingsAction, showMainWindowAction)) { }

    public MainWindow(MainViewModel model)
    {
        InitializeComponent();
        DataContext = model;
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control ||
            DataContext is not MainViewModel vm) return;
        // Leave native text editing (including undo and selection replacement) to the TextBox.
        if (ResultEditor.IsKeyboardFocusWithin && !Platform.HasImage()) return;
        e.Handled = true;
        if (!e.IsRepeat) vm.PasteImageCommand.Execute(null);
    }

    private void OnDragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm ||
            e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        e.Handled = true;
        await vm.LoadAndOcrAsync(files[0]);
    }
}
