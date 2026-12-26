using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgenteMultimidia.Desktop.Views;

/// <summary>
/// Confirmação de ações irreversíveis. "Cancelar" é o padrão tanto no Enter quanto no Esc.
/// </summary>
internal sealed class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string actionLabel)
    {
        Title = title;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Button cancel = new() { Content = "Cancelar", IsCancel = true, IsDefault = true };
        cancel.Click += (_, _) => Close(false);
        Button confirm = new() { Content = actionLabel };
        confirm.Click += (_, _) => Close(true);

        Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Spacing = 18,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, confirm }
                }
            }
        };

        Opened += (_, _) => cancel.Focus();
    }
}
