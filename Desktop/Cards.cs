namespace AlgoTrade;

public partial class MainWindow
{
    private Border CardView(Card card)
    {
        bool Locked() => card.Rules.Any(r => r.Locked || engines.GetValueOrDefault(r)?.Busy == true);
        var settings = Icon("\uE713", "Настройки монеты", () => { if (!Locked()) ContractSettings(card); });
        var remove = Icon("\uE74D", "Убрать монету", () =>
        {
            if (Locked() || card.Rules.Count > 0 && !Confirm($"Удалить карточку {card.Symbol} и её остановленные стратегии?")) return;
            foreach (var r in card.Rules) engines.Remove(r);
            Selected.Cards.Remove(card);
            vault.Save();
            Render();
        });
        refresh.Add(() => settings.IsEnabled = remove.IsEnabled = !Locked());
        Button plus = null!;
        plus = Icon("\uE710", "Добавить стратегию", () => Functions(card, plus));
        plus.Foreground = plus.BorderBrush = ColorOf("pink");
        plus.Background = new SolidColorBrush(Color.FromRgb(52,42,66));
        var heading = Brand(card.Symbol,true);
        heading.ToolTip = "KuCoin Futures · " + Selected.Name;
        var body = Stack(Ends(heading, Row(settings, remove.Space(left:5), plus.Space(left:5))),
            LabelText($"{(Selected.Name == "KuCoin Futures" ? Selected.Name : "KuCoin  ·  " + Selected.Name)}  ·  {card.Margin}  {card.Leverage}×", 11, "muted").Space(5),
            new Border { Background = ColorOf("line"), Height = 1 }.Space(9),
            LabelText("Стратегии", 12, "muted", true).Space(8));
        if (card.Rules.Count == 0) body.Children.Add(LabelText("Стратегий пока нет", 12,"muted").Space(6));
        foreach (var rule in card.Rules) body.Children.Add(RuleView(card, rule));
        var box = Box(body, "surface",12,11);
        box.MinHeight = 122;
        return box;
    }

    private FrameworkElement RuleView(Card c, Rule r)
    {
        var p = r.Config;
        Button edit = null!;
        edit = Icon("\uE713", "Изменить стратегию", () => EditForm(c, edit, r), true);
        var remove = Icon("\uE74D", "Удалить стратегию", () =>
        {
            if (r.Locked || !Confirm($"Удалить стратегию {c.Symbol} · {r.Side}?")) return;
            c.Rules.Remove(r);
            engines.Remove(r);
            vault.Save();
            Render();
        }, true);
        var head = Ends(LabelText(r.Spread != null ? "Сбор спреда" : r.Grid == null ? "Лимитка за спредом" : "Сетка за спредом",13,"ink",true), Row(edit, remove));
        string summary = $"{r.Side}  ·  {Num(p.Notional)} USDT  ·  {Num(p.Offset)}%  ·  порог {Num(p.Threshold)}%";
        var details = LabelText(summary,11,"muted");
        var status = LabelText("",12);
        var action = Btn("", () => Toggle(c, r));
        action.MinHeight = 27;
        action.FontSize = 12;
        var reference = LabelText("",12);
        var limit = LabelText("",12);
        var size = LabelText("",12);
        var filled = LabelText("",12);
        var log = LabelText("",11);
        var latest = LabelText("",11);
        var journal = Btn("›  Журнал", () =>
        {
            log.Visibility = log.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            latest.Visibility = log.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        });
        journal.HorizontalAlignment = HorizontalAlignment.Left;
        journal.Background = Brushes.Transparent;
        journal.Padding = new(0);
        journal.Foreground = ColorOf("muted");
        journal.MinHeight = 22;
        journal.FontSize = 12;
        journal.BorderThickness = new(0);
        log.Visibility = Visibility.Collapsed;
        var history = new ScrollViewer { MaxHeight = 132, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = log };
        FrameworkElement Metric(string title, TextBlock value)
        {
            value.FontFamily = Mono;
            return Stack(LabelText(title,11,"muted"),value.Space(1)).Space(6);
        }
        var body = Stack(head, details, Ends(status.Space(right:5), action).Space(7),
            new Border { Background = ColorOf("line"), Height = 1 }.Space(7),
            r.Spread == null
                ? Pair(Metric(p.Side == Direction.Long ? "Лучший bid" : "Лучший ask", reference), Metric(r.Grid == null ? "Цена лимитки" : "Диапазон цен", limit))
                : Pair(Metric("Лонг · зона / вход",reference),Metric("Шорт · зона / вход",limit)),
            Metric(r.Spread != null ? "Защита Binance" : r.Grid == null ? "Объём заявки" : "Выставлено",size), Metric("Исполнено", filled),
            new Border { Background = ColorOf("line"), Height = 1 }.Space(7),
            journal.Space(4),history,latest);
        refresh.Add(() =>
        {
            var engine = engines.GetValueOrDefault(r);
            var active = r.Locked;
            edit.IsEnabled = remove.IsEnabled = !active && engine?.Busy != true;
            status.Text = "●  " + (active && !Selected.Verified ? Selected.State : r.Status);
            status.Foreground = ColorOf(!active ? "red" : r.Status is "Работает" or "Ждём закрытия" && Selected.Verified ? "green" : "pink");
            action.Content = active ? "Остановить" : "Запустить";
            action.IsEnabled = r.Intent != Intent.Stop && !draining && (active || engine?.Busy != true);
            reference.Text = engine?.Market is decimal mark ? Num(mark) : "—";
            if (r.Spread != null) ShowSpread(r,engine,details,reference,limit,size,filled);
            else if (r.Grid == null)
            {
                limit.Text = r.Order is { } o ? Num(o.Price) : "—";
                size.Text = r.Order is { } order
                    ? $"{Num((order.Size - order.Seen) * order.Price * order.Multiplier)} USDT · {order.Size - order.Seen} контр. ({Num(p.Notional)})"
                    : $"—  ({Num(p.Notional)} USDT)";
                filled.Text = (r.Target == 0 ? "0%" : $"{100m * r.Filled / r.Target:0.##}%") +
                    $" · {Num(r.FilledValue)} USDT · {r.Filled} контр." +
                    (r.PreviousValue == 0 ? "" : $"\nРанее в этом запуске +{Num(r.PreviousValue)} USDT");
            }
            journal.Content = (log.Visibility == Visibility.Visible ? "⌄" : "›") + $"  Журнал   {r.History.Count}";
            latest.Text = r.History.FirstOrDefault() ?? "";
            if (log.Visibility == Visibility.Visible) log.Text = string.Join("\n\n",r.History);
        });
        if (r.Grid != null) AddGridLevels(body, r, details, limit, size, filled);
        if (r.Exit != null) AddExitView(body,r,r.Exit);
        return Box(body,"panel",9).Space(8);
    }

    private void Functions(Card c, Button anchor)
    {
        var body = Row();
        var options = Stack();
        void AddOption(string title, Func<Border> form)
        {
            Button option = null!;
            option = Btn(title + "    ›", () =>
            {
                foreach (Button button in options.Children) button.BorderBrush = ColorOf("line");
                option.BorderBrush = ColorOf("accent");
                if (body.Children.Count > 1) body.Children.RemoveAt(1);
                body.Children.Add(form().Space(left:7));
            });
            option.Background = ColorOf("panel");
            options.Children.Add(option.Space(6));
        }
        AddOption("Лимитка за спредом", () => Form(c, null));
        AddOption("Сетка за спредом", () => GridForm(c, null));
        AddOption("Сбор спреда", () => SpreadForm(c, null));
        var menu = Box(Stack(Ends(LabelText("Функции",13,"muted",true), Icon("\uE711","Закрыть",ClosePopup,true)),options), "surface");
        menu.Width = 206;
        menu.VerticalAlignment = VerticalAlignment.Top;
        body.Children.Add(menu);
        ShowPopup(anchor, body);
    }

    private void EditForm(Card c, Button anchor, Rule rule)
    {
        if (!rule.Locked) ShowPopup(anchor, rule.Spread != null ? SpreadForm(c,rule) : rule.Grid == null ? Form(c,rule) : GridForm(c,rule));
    }

    private Border Form(Card c, Rule? r)
    {
        var p = r?.Config ?? new(Direction.Long,100,.2m,.5m,Partial.Remainder,false,null);
        bool shortSide = p.Side == Direction.Short;
        bool fresh = p.Partial == Partial.NewOrder;
        var amount = new TextBox { Text = Num(p.Notional) };
        var distance = new TextBox { Text = Num(p.Offset) };
        var threshold = new TextBox { Text = Num(p.Threshold) };
        var notify = new TextBox { Text = p.Early is decimal n ? Num(n) : "" };
        var repeat = new CheckBox { Content = "Повтор после закрытия позиции", IsChecked = p.Repeat };
        var after = ExitEditor(r?.Exit);
        var warning = LabelText("Каждое частичное исполнение запускает новый полный номинал. Позиция может расти без ограничения.",12,"pink").Space(6);
        var error = LabelText("",12,"red").Space(6);
        var save = Btn("Готово", () =>
        {
            try
            {
                var config = new Parameters(shortSide ? Direction.Short : Direction.Long, Parse(amount), Parse(distance),
                    Parse(threshold), fresh ? Partial.NewOrder : Partial.Remainder, repeat.IsChecked == true,
                    string.IsNullOrWhiteSpace(notify.Text) ? null : Parse(notify));
                config.Validate();
                var exit = after.Read();
                if (r == null) c.Rules.Add(new() { Config = config, Exit = exit });
                else if (!r.Locked) { r.Config = config; r.Exit = exit; r.ResetCycle(); r.PreviousValue = 0; r.Status = "Остановлена"; }
                vault.Save();
                Render();
            }
            catch (Rejected e) { error.Text = e.Message; }
        }, true);
        save.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = Stack(Ends(LabelText("Лимитка за спредом",15,"ink",true),Icon("\uE711","Закрыть",ClosePopup,true)),
            Pair(Stack(LabelText("Направление",12,"muted",true).Space(10,0,0,4),
                    Choice("Лонг","Шорт",shortSide, value => shortSide = value)),Field("Номинал, USDT",amount)),
            Pair(Field("Отступ, %",distance),Field("Порог перестановки, %",threshold)),
            LabelText("Частичное исполнение",12,"muted",true).Space(10,0,0,4),
            Choice("Двигать остаток","Новая лимитка",fresh, value =>
            {
                fresh = value;
                warning.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            }),warning,after.Panel,repeat,Field("Ранний сигнал, %  ·  необязательно",notify),error,save.Space(5));
        var box = Box(panel,"surface",14,11);
        box.Width = 346;
        box.BorderBrush = ColorOf("muted");
        return box;
    }

    private void ContractSettings(Card c)
    {
        var body = Stack();
        var dialog = Dialog(this,"Настройки монеты",390,body);
        var leverage = new TextBox { Text = c.Leverage.ToString() };
        bool isolated = c.Margin == Core.Margin.Isolated;
        var available = LabelText("—",13);
        var error = LabelText("",12,"red");
        var panel = Stack(Brand(c.Symbol,true), Field("Плечо, ×",leverage),
            LabelText("Режим маржи",12,"muted").Space(9,0,0,4),
            Choice("Cross","Isolated",isolated,v => isolated = v),
            Box(Ends(LabelText("Доступная маржа",12,"muted"), available)).Space(12),
            LabelText("Параметры применяются ко всем правилам этого контракта при запуске. Для изменения режима и плеча Cross контракт должен быть свободен.",12,"muted").Space(9),
            error.Space(8),
            Pair(Btn("Отмена", dialog.Close),Btn("Сохранить", () =>
            {
                if (!int.TryParse(leverage.Text, out int n) || n < 1) { error.Text = "Плечо должно быть целым числом от 1."; return; }
                c.Leverage = n;
                c.Margin = isolated ? Core.Margin.Isolated : Core.Margin.Cross;
                vault.Save();
                dialog.Close();
                Render();
            },true)).Space(10));
        body.Children.Add(panel);
        if (Selected.Api is { } api && Selected.Verified)
            dialog.Loaded += async (_,_) =>
            {
                try { available.Text = Num(await api.Balance()) + " USDT"; }
                catch { available.Text = "Нет связи"; }
            };
        dialog.ShowDialog();
    }
}
