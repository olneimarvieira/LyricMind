using AgenteMultimidia.Desktop.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace AgenteMultimidia.Desktop.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && !IsTextEntryControl(e.Source))
        {
            bool hasPrimaryShortcutModifier = e.KeyModifiers.HasFlag(KeyModifiers.Meta)
                || e.KeyModifiers.HasFlag(KeyModifiers.Control);

            switch (e.Key)
            {
                case Key.Space when !IsInteractiveButtonControl(e.Source):
                    vm.TogglePauseCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.Right when e.KeyModifiers == KeyModifiers.None:
                    if (vm.IsWorshipTab)
                    {
                        vm.NextSlideCommand.Execute(null);
                        e.Handled = true;
                    }
                    else if (vm.IsSermonTab)
                    {
                        vm.NextBibleVerseCommand.Execute(null);
                        e.Handled = true;
                    }
                    break;

                case Key.Left when e.KeyModifiers == KeyModifiers.None:
                    if (vm.IsWorshipTab)
                    {
                        vm.PrevSlideCommand.Execute(null);
                        e.Handled = true;
                    }
                    else if (vm.IsSermonTab)
                    {
                        vm.PrevBibleVerseCommand.Execute(null);
                        e.Handled = true;
                    }
                    break;

                case Key.S when hasPrimaryShortcutModifier && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                    // Exige Cmd+Shift+S (macOS) ou Ctrl+Shift+S (Windows/Linux) para nunca ativar AO VIVO por esbarrão.
                    vm.ToggleShadowCommand.Execute(null);
                    e.Handled = true;
                    break;

                case Key.F9:
                    vm.ToggleHideTextCommand.Execute(null);
                    e.Handled = true;
                    break;
            }
        }

        base.OnKeyDown(e);
    }

    private static bool IsTextEntryControl(object? source) =>
        source is TextBox or ComboBox or NumericUpDown;

    private static bool IsInteractiveButtonControl(object? source) =>
        source is Button or ToggleButton or CheckBox;

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.Shutdown();
        }

        base.OnClosed(e);
    }
}
