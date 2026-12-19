using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace AlgoTrade;

public partial class MainWindow : Window
{
    private readonly Vault vault;
    private readonly Workspace data;
    private readonly Exchange market = new();
    private Profile Selected => data.Profiles[data.Selected];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly Forms.NotifyIcon tray = new();
    private readonly Dictionary<Rule, Engine> engines = [];
    private readonly List<Action> refresh = [];
    private Contract[] all = [];
    private bool stars, descending = true, open = true, exiting, loading;
    private string sort = "volume";
    private Point? origin;
    private Coin? pressed;
    private Popup? floating;
    private DateTimeOffset marketAt;
    private readonly Dictionary<Profile, DateTimeOffset> retryAt = [];

    internal MainWindow(Vault store)
    {
        vault = store;
        data = vault.Data;
        InitializeComponent();
        Dark(this);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width * .96);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height * .94);
        SizeChanged += (_, _) => Resize();
        LocationChanged += (_, _) => ClosePopup();
        CollapseDrawer.Click += (_, _) => PanelOpen(false);
        Reveal.Click += (_, _) => PanelOpen(true);
        Picker.Click += (_, _) => Pick();
        Settings.Click += (_, _) => Preferences();
        ClearSearch.Click += (_, _) => Search.Clear();
        Search.TextChanged += (_, _) => Filter();
        OnlyStars.Click += (_, _) => { stars = !stars; Filter(); };
        ByChange.Click += (_, _) => Sort("change");
        ByVolume.Click += (_, _) => Sort("volume");
        ByName.Click += (_, _) => Sort("name");
        Coins.KeyDown += (_, e) => { if (e.Key == Key.Enter && Coins.SelectedItem is Coin coin) Add(coin.Symbol); };
        PreviewMouseMove += MoveCoin;
        PreviewMouseLeftButtonUp += (_, _) => { origin = null; pressed = null; };
        Work.DragOver += (_, e) =>
        {
            if (e.Data.GetData("AlgoTrade.Contract") is not string) { e.Effects = DragDropEffects.None; return; }
            e.Effects = DragDropEffects.Copy;
            var at = e.GetPosition(Work);
            PreviewCard.Margin = new(Math.Clamp(at.X-25, 4, Math.Max(5, Work.ActualWidth-305)),
                Math.Clamp(at.Y-20, 4, Math.Max(5,Work.ActualHeight-126)),0,0);
            PreviewCard.Visibility = Visibility.Visible;
        };
        Work.DragLeave += (_, _) => PreviewCard.Visibility = Visibility.Collapsed;
        Work.Drop += (_, e) => { if (e.Data.GetData("AlgoTrade.Contract") is string symbol) Add(symbol); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) ClosePopup(); };
        Deactivated += (_, _) => ClosePopup();
        Closing += (_, e) => { if (!exiting) { e.Cancel = true; Hide(); } };
        Loaded += (_, _) =>
        {
            SetupTray();
            Resize();
            Render();
            timer.Tick += (_, _) => Pulse();
            timer.Start();
            Pulse();
        };
    }

    internal void Freeze()
    {
        timer.Stop();
        StopSpreadFeeds();
        foreach (var p in data.Profiles) p.Api?.Dispose();
        IsEnabled = false;
    }

    private void Resize()
    {
        ClosePopup();
        double width = Math.Clamp(ActualWidth * .34, 388, 474);
        Market.Width = width - 1;
        Drawer.Width = open ? width : 0;
        Heading.FontSize = Math.Clamp((ActualWidth - Drawer.Width - 200) / 11, 17, 27);
    }

    private void PanelOpen(bool value)
    {
        open = value;
        double target = value ? Market.Width + 1 : 0;
        var slide = new DoubleAnimation(Drawer.ActualWidth, target, TimeSpan.FromMilliseconds(180))
        { FillBehavior = FillBehavior.Stop, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        Drawer.Width = target;
        Drawer.BeginAnimation(WidthProperty, slide);
        Reveal.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        Heading.FontSize = Math.Clamp((ActualWidth - target - 200) / 11, 17, 27);
        if (value) Search.Focus(); else Reveal.Focus();
    }

    private void ClosePopup()
    {
        if (floating != null) floating.IsOpen = false;
        floating = null;
    }
    private void ShowPopup(FrameworkElement anchor, FrameworkElement content, bool below = false)
    {
        ClosePopup();
        floating = new Popup { PlacementTarget = anchor, Placement = below ? PlacementMode.Bottom : PlacementMode.Right,
            StaysOpen = false, AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade,
            HorizontalOffset = below ? 0 : 6, VerticalOffset = below ? 5 : 0,
            Child = new ScrollViewer { FontFamily = FontFamily, FontSize = 14, Content = content, MaxHeight = SystemParameters.WorkArea.Height - 30,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } };
        content.SizeChanged += (_, e) =>
        {
            if (below || floating?.PlacementTarget != anchor || !anchor.IsLoaded) return;
            var at = anchor.TranslatePoint(new Point(anchor.ActualWidth,0), this);
            floating.HorizontalOffset = Math.Min(6, ActualWidth - at.X - e.NewSize.Width - 10);
        };
        floating.Child.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) ClosePopup(); };
        floating.IsOpen = true;
    }
    private void Pick()
    {
        var list = Stack();
        foreach (var profile in data.Profiles)
        {
            var b = Btn(Ends(Brand(profile.Name), LabelText(profile == Selected ? "✓" : "", 15, "pink")), () =>
            {
                data.Selected = data.Profiles.IndexOf(profile);
                ClosePopup();
                vault.Save();
                Render();
            });
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            list.Children.Add(b.Space(3));
        }
        list.Children.Add(Btn("+   Добавить подключение", () => { ClosePopup(); Preferences(); }).Space(5));
        var box = Box(list, "surface", 6);
        box.Width = Picker.ActualWidth;
        ShowPopup(Picker, box, true);
    }

    private void Render()
    {
        ClosePopup();
        Picker.Content = Ends(Brand(Selected.Name), LabelText("⌄", 15, "muted"));
        Picker.BorderBrush = ColorOf(Selected.Verified ? "green" : "line");
        Cards.Children.Clear();
        refresh.Clear();
        foreach (var card in Selected.Cards) Cards.Children.Add(CardView(card));
        Filter();
        Refresh();
    }

    private void Refresh()
    {
        foreach (var action in refresh) action();
        Picker.BorderBrush = ColorOf(Selected.Verified ? "green" : "line");
        Picker.ToolTip = Selected.State;
    }

    private async void FetchMarket()
    {
        loading = true;
        try
        {
            all = await market.Contracts();
            marketAt = DateTimeOffset.UtcNow.AddSeconds(35);
            Filter();
        }
        catch
        {
            marketAt = DateTimeOffset.UtcNow.AddSeconds(10);
            if (all.Length == 0) Empty.Text = "Рынок недоступен. Повтор через 10 секунд.";
            else ByVolume.ToolTip = "Нет связи. Показаны последние данные.";
        }
        finally { loading = false; }
    }

    private sealed record Coin(Contract Item, bool Favorite, bool CanAdd)
    {
        public string Symbol => Item.Symbol;
        public string Star => Favorite ? "★" : "☆";
        public Brush StarColor => ColorOf(Favorite ? "pink" : "muted");
        public string Sign => CanAdd ? "+" : "✓";
        public Brush ChangeColor => ColorOf(Item.Change < 0 ? "red" : "green");
        public string Change => Item.Change.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%";
        public string FullVolume => Item.Volume.ToString("N2") + " USDT";
        public string Volume => Item.Volume switch
        {
            >= 1_000_000_000 => $"{Item.Volume / 1_000_000_000:0.##}B",
            >= 1_000_000 => $"{Item.Volume / 1_000_000:0.##}M",
            >= 1_000 => $"{Item.Volume / 1_000:0.##}K",
            _ => $"{Item.Volume:0.##}"
        };
    }
    private void Sort(string key)
    {
        descending = sort == key ? !descending : key != "name";
        sort = key;
        Filter();
    }

    private void Filter()
    {
        string Arrow(string s) => sort == s ? descending ? " ↓" : " ↑" : "";
        ByName.Content = "Тикер" + Arrow("name");
        ByVolume.Content = "Объём 24 ч" + Arrow("volume") + "\nUSDT";
        ByChange.Content = "24 ч, %" + Arrow("change");
        OnlyStars.Content = stars ? "★" : "☆";
        OnlyStars.Foreground = ColorOf(stars ? "pink" : "muted");
        var query = Search.Text.Trim().ToUpperInvariant();
        Hint.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var list = all.Where(c => (!stars || data.Favorites.Contains(c.Symbol)) &&
            (c.Symbol.Contains(query) || c.Symbol == "XBTUSDTM" && "BTCUSDTM".Contains(query)));
        IEnumerable<Contract> ordered = sort switch
        {
            "name" => list.OrderBy(x => x.Symbol),
            "change" => list.OrderBy(x => x.Change),
            _ => list.OrderBy(x => x.Volume)
        };
        if (descending) ordered = ordered.Reverse();
        var used = Selected.Cards.Select(c => c.Symbol).ToHashSet();
        var rows = ordered.Select(c => new Coin(c, data.Favorites.Contains(c.Symbol), !used.Contains(c.Symbol))).ToList();
        Coins.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (all.Length != 0) Empty.Text = stars ? "Избранные монеты не найдены" : "Монеты не найдены";
    }

    private void Favorite(object sender, RoutedEventArgs e)
    {
        var key = ((Coin)((Button)sender).DataContext).Symbol;
        if (!data.Favorites.Add(key)) data.Favorites.Remove(key);
        vault.Save();
        Filter();
    }
    private void AddFromRow(object sender, RoutedEventArgs e) => Add(((Coin)((Button)sender).DataContext).Symbol);
    private void MouseDownCoin(object sender, MouseButtonEventArgs e)
    {
        origin = null;
        for (var v = e.OriginalSource as DependencyObject; v != null && v != sender; v = VisualTreeHelper.GetParent(v))
            if (v is Button) return;
        pressed = (Coin)((FrameworkElement)sender).DataContext;
        origin = e.GetPosition(Coins);
        if (e.ClickCount == 2) Add(((Coin)((FrameworkElement)sender).DataContext).Symbol);
    }
    private void MoveCoin(object? sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || origin == null ||
            (e.GetPosition(Coins) - origin.Value).Length < 6) return;
        var coin = pressed;
        origin = null;
        pressed = null;
        if (coin?.CanAdd != true) return;
        Mouse.Capture(null);
        PreviewCard.Child = Stack(Brand(coin.Symbol,true), LabelText("Стратегии",12,"muted").Space(12),
            LabelText("Стратегий пока нет",12,"muted").Space(6));
        try { DragDrop.DoDragDrop(Coins, new DataObject("AlgoTrade.Contract", coin.Symbol), DragDropEffects.Copy); }
        finally { PreviewCard.Visibility = Visibility.Collapsed; }
    }
    private void Add(string symbol)
    {
        if (Selected.Cards.Any(x => x.Symbol == symbol) || !all.Any(c => c.Symbol == symbol)) return;
        Selected.Cards.Add(new() { Symbol = symbol });
        vault.Save();
        Render();
        ((FrameworkElement)Cards.Children[Cards.Children.Count - 1]).BringIntoView();
    }
}
