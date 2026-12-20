using AgenteMultimidia.Desktop.ViewModels;
using Avalonia.Controls;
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
        if (e.Source is not TextBox && DataContext is MainWindowViewModel vm)
        {
            switch (e.Key)
            {
                case Key.Space:
                    vm.TogglePauseCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Key.Right:
                    vm.NextSlideCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Key.Left:
                    vm.PrevSlideCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Key.R:
                    vm.ChorusCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Key.S:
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

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.Shutdown();
        }

        base.OnClosed(e);
    }
}
