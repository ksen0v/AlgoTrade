using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Shapes;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Path = System.Windows.Shapes.Path;

namespace AlgoTrade;

internal static class UI
{
    internal static Brush ColorOf(string name) => (Brush)Application.Current.FindResource(name);
    internal static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    internal static string Num(decimal n) => n.ToString("0.##########", CultureInfo.InvariantCulture);
    internal static decimal Parse(TextBox field) =>
        decimal.TryParse(field.Text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
        ? n : throw new Rejected("Введите положительное число.");
    internal static string Problem(Exception e) => e is Rejected r ? r.Message : "Не удалось связаться с KuCoin. Проверьте сеть и доступность API.";
    internal static TextBlock LabelText(string value, double size = 13, string color = "ink", bool bold = false) =>
        new() { Text = value, FontSize = size, Foreground = ColorOf(color), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    internal static StackPanel Stack(params UIElement[] elements)
    {
        var box = new StackPanel();
        foreach (var e in elements) box.Children.Add(e);
        return box;
    }
    internal static StackPanel Row(params UIElement[] elements)
    {
        var panel = Stack(elements);
        panel.Orientation = Orientation.Horizontal;
        return panel;
    }
    internal static Grid Pair(UIElement a, UIElement b)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = new(9) });
        grid.ColumnDefinitions.Add(new());
        Grid.SetColumn(b, 2);
        grid.Children.Add(a);
        grid.Children.Add(b);
        return grid;
    }
    internal static DockPanel Ends(UIElement left, UIElement right)
    {
        var panel = new DockPanel();
        DockPanel.SetDock(right, Dock.Right);
        panel.Children.Add(right);
        panel.Children.Add(left);
        return panel;
    }
    internal static Border Box(UIElement child, string bg = "panel", double padding = 10, int radius = 8) =>
        new() { Background = ColorOf(bg), CornerRadius = new(radius), BorderThickness = new(1),
            BorderBrush = ColorOf("line"), Child = child, Padding = new(padding), SnapsToDevicePixels = true };
    internal static T Space<T>(this T element, double top = 0, double left = 0, double right = 0, double bottom = 0) where T : FrameworkElement
    { element.Margin = new(left, top, right, bottom); return element; }

    internal static Button Btn(object content, Action click, bool accent = false)
    {
        var b = new Button { Content = content, FontSize = 13 };
        if (accent)
        {
            b.Foreground = ColorOf("base");
            b.Background = b.BorderBrush = ColorOf("accent");
            b.FontWeight = FontWeights.Bold;
        }
        b.Click += (_, _) => click();
        return b;
    }
    internal static Button Icon(string glyph, string hint, Action click, bool small = false)
    {
        var b = Btn(glyph, click);
        b.Width = b.Height = b.MinHeight = small ? 24 : 31;
        b.Foreground = ColorOf("muted");
        b.Background = small ? Brushes.Transparent : ColorOf("panel");
        if (small) b.BorderThickness = new(0);
        b.Padding = new(0);
        b.FontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets");
        b.FontSize = small ? 13 : 15;
        b.ToolTip = hint;
        AutomationProperties.SetName(b, hint);
        return b;
    }
    internal static StackPanel Brand(string title, bool ticker = false)
    {
        var icon = new Path { Data = Geometry.Parse("M5 5v14m0-7 7-7 5 5m-5-5 3-3m-3 17 5-5m-5 5 3 3m-3-3-7-7m8 0h.01"),
            Stroke = ColorOf("green"), StrokeThickness = 1.8, Stretch = Stretch.Uniform, Width = 16, Height = 18 };
        var f = Box(LabelText("F", 11, "pink", true), "field", 0, 4);
        f.Background = new SolidColorBrush(Color.FromArgb(36,236,72,153));
        f.Width = f.Height = 17;
        f.BorderThickness = new(0);
        ((TextBlock)f.Child).HorizontalAlignment = HorizontalAlignment.Center;
        var name = LabelText(title, 14, "ink", true);
        if (ticker) name.FontFamily = Mono;
        return Row(icon, f.Space(0,7,7), name);
    }
    internal static StackPanel Field(string title, Control field)
    {
        AutomationProperties.SetName(field, title);
        return Stack(LabelText(title, 12, "muted", true).Space(bottom: 4), field).Space(10);
    }

    internal static Grid Choice(string left, string right, bool second, Action<bool> set)
    {
        Button a = null!, b = null!;
        void Select(bool value)
        {
            foreach (var item in new[] { a, b })
            {
                bool on = (item == b) == value;
                item.Background = on ? new SolidColorBrush(Color.FromRgb(60,40,65)) : ColorOf("field");
                item.BorderBrush = ColorOf(on ? "accent" : "line");
                item.Foreground = ColorOf(on ? "pink" : "ink");
                item.Padding = new(3,3,3,3);
                item.FontSize = 12;
            }
            set(value);
        }
        a = Btn(left, () => Select(false));
        b = Btn(right, () => Select(true));
        Select(second);
        return Pair(a,b);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
    internal static void Dark(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            int yes = 1;
            var handle = new WindowInteropHelper(window).Handle;
            DwmSetWindowAttribute(handle, 20, ref yes, 4);
            int color = 0x1e1917;
            DwmSetWindowAttribute(handle, 35, ref color, 4);
        };
    }

    internal static Window Dialog(Window owner, string title, int width, FrameworkElement content)
    {
        var dialog = new Window
        {
            Owner = owner, Title = title, Width = width, Style = (Style)Application.Current.FindResource("Shell"),
            Content = new ScrollViewer { Content = content.Space(15,17,17,17), VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxHeight = SystemParameters.WorkArea.Height - 40
        };
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        Dark(dialog);
        return dialog;
    }
}

public sealed class CardGrid : Panel
{
    private int columns;
    private double height;
    protected override Size MeasureOverride(Size size)
    {
        columns = Math.Max(1, (int)((size.Width + 14) / 304));
        var width = Math.Max(1, (size.Width + 14) / columns - 14);
        height = 0;
        double row = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            if (i > 0 && i % columns == 0) { height += row + 14; row = 0; }
            Children[i].Measure(new(width, double.PositiveInfinity));
            row = Math.Max(row, Children[i].DesiredSize.Height);
        }
        return new(size.Width, height + row);
    }
    protected override Size ArrangeOverride(Size size)
    {
        double width = (size.Width + 14) / columns - 14, y = 0, row = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            if (i > 0 && i % columns == 0) { y += row + 14; row = 0; }
            var h = Children[i].DesiredSize.Height;
            Children[i].Arrange(new Rect(i % columns * (width + 14), y, Math.Max(0,width), h));
            row = Math.Max(row,h);
        }
        return size;
    }
}
