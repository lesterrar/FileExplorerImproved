using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FileExpImproved;

/// The F1 window: lists every shortcut, and lets the user change or reset each one.
/// Press Change, then the new keys. Esc cancels a change. A key already used by another shortcut is refused.
internal sealed class HotkeysWindow : Window
{
    readonly Dictionary<string, TextBlock> _gestures = new();
    readonly Dictionary<string, Button> _changeButtons = new();
    readonly TextBlock _note;
    readonly Grid _grid = new();
    string _capturing;

    public HotkeysWindow(Window owner)
    {
        Owner = owner;
        // Share the main window's theme brushes, as the other dialogs do.
        if (owner != null) Resources.MergedDictionaries.Add(owner.Resources);
        Title = "Keyboard shortcuts";
        Background = Brushes.Transparent;
        AllowsTransparency = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var a in Hotkeys.All)
        {
            string id = a.Id;
            int row = AddRow(a.Label, Hotkeys.Describe(id), out var gesture);
            _gestures[id] = gesture;
            _changeButtons[id] = AddButton("Change", 2, row, () => StartCapture(id));
            AddButton("Reset", 3, row, () => { Hotkeys.Set(id, a.Key, a.Mods); Refresh(id); });
        }
        // Fixed keys, shown for reference only.
        AddRow("Cancel a running job, leave search, or clear the selection", "Esc", out _);
        AddRow("Action wheel: hold Q, then release over a slice", "Hold Q", out _);

        var heading = new TextBlock { Text = "Keyboard shortcuts", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "FocusFg");
        _note = new TextBlock { Text = "Press Change, then the new keys. Esc cancels.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 0, 0, 10) };
        _note.SetResourceReference(TextBlock.ForegroundProperty, "MutedFg");

        var scroll = new ScrollViewer { Content = _grid, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var reset = Button2("Reset all", "PanelBg", false);
        reset.Click += (_, _) => { Hotkeys.ResetAll(); foreach (var a in Hotkeys.All) Refresh(a.Id); };
        var close = Button2("Close", "SelectedBg", true);
        close.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(reset);
        buttons.Children.Add(close);

        var panel = new StackPanel { Margin = new Thickness(22, 18, 22, 18), Width = 580 };
        panel.Children.Add(heading);
        panel.Children.Add(_note);
        panel.Children.Add(scroll);
        panel.Children.Add(buttons);

        var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Child = panel };
        card.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        card.SetResourceReference(Border.BorderBrushProperty, "FocusFg");
        card.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not Button) DragMove(); };
        Content = card;
        PreviewKeyDown += OnKey;
    }

    // Adds one line: the action's name, its keys, and room for the buttons. Returns the row index.
    int AddRow(string label, string keys, out TextBlock gesture)
    {
        int row = _grid.RowDefinitions.Count;
        _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var name = new TextBlock { Text = label, Margin = new Thickness(0, 4, 12, 4), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextFg");
        gesture = new TextBlock { Text = keys, Margin = new Thickness(0, 4, 12, 4), MinWidth = 160, VerticalAlignment = VerticalAlignment.Center };
        gesture.SetResourceReference(TextBlock.ForegroundProperty, "TextFg");
        Place(name, 0, row);
        Place(gesture, 1, row);
        return row;
    }

    void Place(UIElement element, int column, int row)
    {
        Grid.SetColumn(element, column);
        Grid.SetRow(element, row);
        _grid.Children.Add(element);
    }

    Button AddButton(string text, int column, int row, System.Action onClick)
    {
        var b = Button2(text, "PanelBg", false);
        b.Margin = new Thickness(6, 2, 0, 2);
        b.Padding = new Thickness(10, 3, 10, 3);
        b.Click += (_, _) => onClick();
        Place(b, column, row);
        return b;
    }

    static Button Button2(string text, string background, bool isDefault)
    {
        var b = new Button { Content = text, MinWidth = 96, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0), IsDefault = isDefault, IsCancel = isDefault };
        b.SetResourceReference(Button.BackgroundProperty, background);
        b.SetResourceReference(Button.ForegroundProperty, "TextFg");
        b.SetResourceReference(Button.BorderBrushProperty, "FocusFg");
        return b;
    }

    void Refresh(string id)
    {
        _gestures[id].Text = Hotkeys.Describe(id);
        _changeButtons[id].Content = "Change";
        _capturing = _capturing == id ? null : _capturing;
    }

    void StartCapture(string id)
    {
        if (_capturing != null) Refresh(_capturing);
        _capturing = id;
        _gestures[id].Text = "Press the new keys…";
        _note.Text = $"Changing “{Hotkeys.Label(id)}”. Press the keys, or Esc to cancel.";
        _changeButtons[id].Content = "Cancel";
        Focus();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (_capturing == null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return; // wait for the key that goes with the modifier
        string id = _capturing;
        if (key == Key.Escape)
        {
            Refresh(id);
            _note.Text = "Press Change, then the new keys. Esc cancels.";
            return;
        }
        var mods = Keyboard.Modifiers;
        if (key == Key.Q && mods == ModifierKeys.None)
        {
            _note.Text = "Q is used by the action wheel. Pick another key.";
            return;
        }
        string clash = Hotkeys.Find(key, mods);
        if (clash != null && clash != id)
        {
            _note.Text = $"{Hotkeys.Describe(key, mods)} is already used by “{Hotkeys.Label(clash)}”. Pick another key.";
            return;
        }
        Hotkeys.Set(id, key, mods);
        Refresh(id);
        _note.Text = $"Saved: {Hotkeys.Label(id)} is now {Hotkeys.Describe(key, mods)}.";
    }
}
