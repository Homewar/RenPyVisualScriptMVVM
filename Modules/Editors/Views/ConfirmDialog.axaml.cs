using Avalonia.Controls;
using Avalonia.Interactivity;

namespace RenPyVisualScriptMVVM.Modules.Editors.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
    }

    public ConfirmDialog(string title, string message, string confirmText = "OK")
        : this()
    {
        Title = title;
        MessageTextBlock.Text = message;
        if (message.Length > 250)
        {
            Width = 760;
            Height = 500;
            CanResize = true;
        }
        ConfirmButton.Content = confirmText;
        if (string.Equals(confirmText, "Delete", System.StringComparison.OrdinalIgnoreCase))
        {
            ConfirmButton.Classes.Remove("primary");
            ConfirmButton.Classes.Add("danger");
        }
    }

    private void Confirm_OnClick(object? sender, RoutedEventArgs e)
    {
        Close(true);
    }

    private void Cancel_OnClick(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}
