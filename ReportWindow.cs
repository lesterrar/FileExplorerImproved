using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FileExpImproved;

/// A themed window that shows a plain-text report, with an optional action button (for example, recycle the extra copies).
internal sealed class ReportWindow : Window
{
    public ReportWindow(Window owner, string title, string text, string actionLabel = null, Action action = null)
    {
        Owner = owner;
        if (owner != null) Resources.MergedDictionaries.Add(owner.Resources);
        Title = title;
        Background = Brushes.Transparent;
        AllowsTransparency = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false;
        Width = 640;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var heading = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "FocusFg");

        var body = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0), Padding = new Thickness(8), FontSize = 13,
        };
        body.SetResourceReference(TextBox.BackgroundProperty, "FieldBg");
        body.SetResourceReference(TextBox.ForegroundProperty, "TextFg");
        body.SetResourceReference(TextBox.CaretBrushProperty, "TextFg");
        System.Windows.Automation.AutomationProperties.SetName(body, title);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        if (actionLabel != null && action != null)
        {
            var act = MakeButton(actionLabel, "PanelBg", false);
            act.Click += (_, _) => { Close(); action(); };
            buttons.Children.Add(act);
        }
        var close = MakeButton("Close", "SelectedBg", true);
        close.Click += (_, _) => Close();
        buttons.Children.Add(close);

        var panel = new DockPanel { Margin = new Thickness(22, 18, 22, 18) };
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(heading);
        panel.Children.Add(buttons);
        panel.Children.Add(body);

        var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Child = panel };
        card.SetResourceReference(Border.BackgroundProperty, "PanelBg");
        card.SetResourceReference(Border.BorderBrushProperty, "FocusFg");
        Content = card;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    static Button MakeButton(string text, string background, bool isDefault)
    {
        var b = new Button { Content = text, MinWidth = 120, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0), IsDefault = isDefault, IsCancel = isDefault };
        b.SetResourceReference(Control.BackgroundProperty, background);
        b.SetResourceReference(Control.ForegroundProperty, "TextFg");
        b.SetResourceReference(Control.BorderBrushProperty, "FocusFg");
        return b;
    }
}
