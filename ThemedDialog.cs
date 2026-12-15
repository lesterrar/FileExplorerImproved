using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FileExpImproved;

/// In-app dialog for confirmations, messages and short text prompts. It uses the current theme,
/// so it replaces the Windows message box and input box, which ignore the theme.
internal sealed class ThemedDialog : Window
{
    readonly TextBox _field;
    readonly int _cancel;
    int _choice = -1;

    ThemedDialog(Window owner, string title, string message, string initial, string[] buttons)
    {
        Owner = owner;
        // The theme brushes live in the main window's resources. Share them, or the dialog draws with no colours.
        if (owner != null) Resources.MergedDictionaries.Add(owner.Resources);
        Title = title;
        Background = Brushes.Transparent;
        AllowsTransparency = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _cancel = buttons.Length - 1;

        var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 18), MinWidth = 340, MaxWidth = 520 };
        var heading = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "FocusFg");
        panel.Children.Add(heading);

        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFg");
        panel.Children.Add(text);

        if (initial != null)
        {
            _field = new TextBox { Text = initial, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(6, 4, 6, 4), FontSize = 13 };
            _field.SetResourceReference(TextBox.BackgroundProperty, "FieldBg");
            _field.SetResourceReference(TextBox.ForegroundProperty, "TextFg");
            _field.SetResourceReference(TextBox.CaretBrushProperty, "TextFg");
            _field.SetResourceReference(TextBox.BorderBrushProperty, "FocusFg");
            _field.SelectAll();
            _field.KeyDown += (_, e) => { if (e.Key == Key.Enter) Pick(0); };
            panel.Children.Add(_field);
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            var button = new Button { Content = buttons[i], MinWidth = 96, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0), IsDefault = i == 0, IsCancel = i == _cancel };
            button.SetResourceReference(Button.BackgroundProperty, i == 0 ? "SelectedBg" : "PanelBg");
            button.SetResourceReference(Button.ForegroundProperty, "TextFg");
            button.SetResourceReference(Button.BorderBrushProperty, "FocusFg");
            button.Click += (_, _) => Pick(index);
            row.Children.Add(button);
        }
        panel.Children.Add(row);

        var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Child = panel };
        card.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        card.SetResourceReference(Border.BorderBrushProperty, "FocusFg");
        card.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        Content = card;

        Loaded += (_, _) => (_field ?? (IInputElement)row.Children[0])?.Focus();
    }

    void Pick(int index)
    {
        _choice = index;
        DialogResult = true;
        Close();
    }

    static int Ask(Window owner, string title, string message, string[] buttons, string initial, out string text)
    {
        var dialog = new ThemedDialog(owner, title, message, initial, buttons);
        dialog.ShowDialog();
        text = dialog._field?.Text;
        return dialog._choice < 0 ? buttons.Length - 1 : dialog._choice;
    }

    /// True when the first button (Yes, Delete...) is chosen.
    public static bool Confirm(Window owner, string title, string message, string yes = "Yes", string no = "No") =>
        Ask(owner, title, message, new[] { yes, no }, null, out _) == 0;

    public static void Info(Window owner, string title, string message) =>
        Ask(owner, title, message, new[] { "OK" }, null, out _);

    /// The typed text, or null when cancelled.
    public static string Prompt(Window owner, string title, string label, string initial)
    {
        int choice = Ask(owner, title, label, new[] { "OK", "Cancel" }, initial ?? "", out string text);
        return choice == 0 ? text : null;
    }
}
