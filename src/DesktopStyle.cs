using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Modpack;

internal static class DesktopStyle
{
    internal static readonly Brush Text = Brush("#F4F4F5");
    internal static readonly Brush Muted = Brush("#BCBEC6");
    internal static readonly Brush Panel = Brush("#222328");

    internal static Brush Brush(string hex) =>
        new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    internal static void Apply(Window window, string title, double width, double height)
    {
        window.Title = title;
        window.Width = width;
        window.Height = height;
        window.MinWidth = 480;
        window.MinHeight = 390;
        window.Background = Brush("#16171A");
        window.Foreground = Text;
        window.FontFamily = new FontFamily("Segoe UI");
        window.FontSize = 14;
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
            new Uri("pack://application:,,,/ModStack.ico", UriKind.Absolute));

        var buttons = new Style(typeof(Button));
        buttons.Setters.Add(new Setter(Control.BackgroundProperty, Brush("#32343C")));
        buttons.Setters.Add(new Setter(Control.ForegroundProperty, Text));
        buttons.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(13, 9, 13, 9)));
        buttons.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 8)));
        window.Resources.Add(typeof(Button), buttons);
    }

    internal static TextBlock Label(string text, double size = 14, bool bold = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = bold ? Text : Muted,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 0, 0, 8)
    };

    internal static Button Button(string text, RoutedEventHandler handler)
    {
        var button = new Button { Content = text };
        button.Click += handler;
        return button;
    }

    internal static Border Card(UIElement child) => new()
    {
        Child = child, Background = Panel, CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(1), BorderBrush = Brush("#373942"),
        Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 12)
    };

    internal static FrameworkElement Header(Window window, string title)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var icon = new Image { Source = window.Icon, Width = 44, Height = 44, Margin = new Thickness(0, 0, 12, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        var labels = new StackPanel();
        labels.Children.Add(Label(title, 27, true));
        labels.Children.Add(Label("Version 1.0.0"));
        header.Children.Add(labels);
        return header;
    }
}
