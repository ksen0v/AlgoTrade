namespace AlgoTrade;

public partial class MainWindow
{
    private static string ModeName(GridPartial mode) => mode switch
    {
        GridPartial.Keep => "Сохранить уровни",
        GridPartial.Redistribute => "Распределить остаток",
        _ => "Полный номинал"
    };

    private static string LevelLine(GridLevel l) =>
        $"{l.Index + 1,2}   {Num(l.Price),12}   {l.Size,7}   {Num(l.Value),12}";

    private Border GridForm(Card card, Rule? editing)
    {
        var config = editing?.Config ?? new(Direction.Long,100,2,.5m,Partial.Remainder,false,null);
        var grid = editing?.Grid ?? new(3,5,GridPartial.Keep);
        var after = ExitEditor(editing?.Exit);
        var side = config.Side;
        var mode = grid.Mode;
        TextBox Input(string value) => new() { Text = value, MaxLength = 16 };
        var amount = Input(Num(config.Notional));
        var near = Input(Num(config.Offset));
        var far = Input(Num(grid.Far));
        var count = Input(grid.Count.ToString());
        var threshold = Input(Num(config.Threshold));
        var notify = Input(config.Early is decimal n ? Num(n) : "");
        var repeat = new CheckBox { Content = "Повтор после закрытия позиции", IsChecked = config.Repeat };
        var help = LabelText("",12).Space(6);
        var modes = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Columns = 3 };
        void SelectMode(GridPartial choice)
        {
            mode = choice;
            foreach (Button b in modes.Children)
            {
                bool on = (GridPartial)b.Tag == mode;
                b.BorderBrush = ColorOf(on ? "accent" : "line");
                b.Background = on ? new SolidColorBrush(Color.FromRgb(60,40,65)) : ColorOf("field");
                b.Foreground = ColorOf(on ? "pink" : "ink");
            }
            help.Foreground = ColorOf(mode == GridPartial.Refill ? "pink" : "muted");
            help.Text = mode switch
            {
                GridPartial.Keep => "Переносим только заявки вне диапазона с учётом их остатка.",
                GridPartial.Redistribute => "Сохраняем заявки внутри диапазона. Остаток USDT делим между свободными уровнями.",
                _ => "При переносе пополняем сетку до полного номинала. Позиция может расти без ограничения."
            };
        }
        foreach (var m in Enum.GetValues<GridPartial>())
        {
            var b = Btn(m switch { GridPartial.Keep => "Сохранить\nуровни", GridPartial.Redistribute => "Распределить\nостаток", _ => "Полный\nноминал" }, () => SelectMode(m));
            b.Tag = m;
            b.FontSize = 12;
            b.Padding = new(3,4,3,4);
            modes.Children.Add(b.Space(right:3));
        }
        SelectMode(mode);
        var preview = LabelText("Получаем цены…",12,"muted",true);
        var rows = LabelText("",11);
        rows.FontFamily = Mono;
        var scroll = new ScrollViewer { Content = rows, MaxHeight = 99, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var note = LabelText("",12,"pink");
        Contract? contract = null;
        Book? quote = null;
        GridPlan? plan = null;
        var adjust = Btn("", () => { if (plan != null) count.Text = plan.Levels.Length.ToString(); });
        adjust.Visibility = Visibility.Collapsed;

        (Parameters p, GridOptions g) Read()
        {
            if (!int.TryParse(count.Text, out int requested) || requested < 2)
                throw new Rejected("Задайте целое число уровней от 2.");
            return (new(side,Parse(amount),Parse(near),Parse(threshold),Partial.Remainder,repeat.IsChecked == true,
                string.IsNullOrWhiteSpace(notify.Text) ? null : Parse(notify)),new(Parse(far),requested,mode));
        }

        var save = Btn("Готово", () =>
        {
            if (plan == null || editing?.Locked == true || !Selected.Cards.Contains(card)) return;
            var (p, g) = Read();
            if (plan.Levels.Length != g.Count) return;
            ExitOptions? exit;
            try { exit = after.Read(); }
            catch (Rejected e) { note.Text = e.Message; return; }
            var r = editing ?? new Rule { Config = p };
            r.Exit = exit;
            if (editing == null) card.Rules.Add(r);
            r.Config = p;
            r.Grid = g;
            r.ResetCycle();
            r.PreviousValue = 0;
            r.Status = "Остановлена";
            engines.Remove(r);
            vault.Save();
            Render();
        },true);
        save.IsEnabled = false;
        save.HorizontalAlignment = HorizontalAlignment.Right;

        void Calculate()
        {
            if (quote == null || contract == null) return;
            save.IsEnabled = false;
            plan = null;
            rows.Text = note.Text = "";
            adjust.Visibility = Visibility.Collapsed;
            try
            {
                var (p, g) = Read();
                plan = GridPlan.Suggest(contract, quote, p, g with { Count = Math.Min(100,g.Count) }, p.Notional);
                preview.Text = $"{(side == Direction.Long ? "Bid" : "Ask")} {Num(plan.Reference)}   ·   {plan.Levels.Length} ур.   ·   {Num(plan.Actual)} USDT";
                rows.Text = " №           Цена    Контр.           USDT\n" + string.Join("\n", plan.Levels.Select(LevelLine));
                if (plan.Levels.Length < g.Count)
                {
                    note.Text = $"Вместо {g.Count} можно выставить {plan.Levels.Length} с учётом шага цены, лота и лимита KuCoin.";
                    adjust.Content = $"Применить {plan.Levels.Length} ур.";
                    adjust.Visibility = Visibility.Visible;
                }
                else save.IsEnabled = true;
            }
            catch (Rejected e) { preview.Text = e.Message; }
            catch (OverflowException) { preview.Text = "Проверьте размер номинала."; }
        }
        foreach (var field in new[] { amount, near, far, count, threshold, notify })
            field.TextChanged += (_,_) => Calculate();
        var direction = Choice("Лонг","Шорт",side == Direction.Short, value =>
        {
            side = value ? Direction.Short : Direction.Long;
            Calculate();
        });
        Button reload = null!;
        async Task Load()
        {
            reload.IsEnabled = save.IsEnabled = false;
            adjust.Visibility = Visibility.Collapsed;
            quote = null;
            rows.Text = note.Text = "";
            preview.Text = "Получаем цены…";
            try
            {
                contract = await market.Instrument(card.Symbol);
                quote = await market.Book(card.Symbol);
                Calculate();
            }
            catch (Exception ex) { preview.Text = Problem(ex); }
            finally { reload.IsEnabled = true; }
        }
        reload = Icon("\uE72C","Обновить расчёт", async () => await Load(),true);
        var panel = Stack(
            Ends(LabelText("Сетка за спредом",15,"ink",true),Icon("\uE711","Закрыть",ClosePopup,true)),
            Pair(Stack(LabelText("Направление",12,"muted",true).Space(10,0,0,4),direction),Field("Всего, USDT",amount)),
            Pair(Field("Отступ от, %",near),Field("Отступ до, %",far)),
            Pair(Field("Число заявок",count),Field("Порог перестановки, %",threshold)),
            LabelText("При перестановке после частичного исполнения",12,"muted",true).Space(10,0,0,5),modes,help,
            after.Panel,repeat, Field("Ранний сигнал, % от номинала  ·  необязательно",notify),
            Box(Stack(Ends(preview,reload),scroll.Space(4)), "field",8).Space(10),
            note.Space(5), Ends(adjust,save).Space(4));
        var box = Box(panel,"surface",14,11);
        box.Width = 382;
        box.BorderBrush = ColorOf("muted");
        box.Loaded += async (_,_) => await Load();
        return box;
    }

    private void AddGridLevels(StackPanel body, Rule r, TextBlock details, TextBlock range, TextBlock amount, TextBlock fills)
    {
        bool expanded = false;
        var levelText = LabelText("",11);
        levelText.FontFamily = Mono;
        var list = new ScrollViewer { Content = levelText, MaxHeight = 165,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        var button = Btn("", () => { expanded = !expanded; Refresh(); });
        button.FontSize = 12;
        button.MinHeight = 26;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        var question = LabelText("",12,"pink");
        var accept = Btn("Подтвердить уровни", () =>
        {
            if (r.Suggested != null && engines.TryGetValue(r, out var engine) &&
                Confirm($"Применить сетку из {r.Suggested.Levels.Length} ур.? Заявки в диапазоне сохраняются.\n" +
                    $"Расчётный объём {Num(r.Suggested.Actual)} USDT. Перед отправкой цены будут обновлены."))
                engine.ApproveGrid();
        },true);
        var proposal = Stack(question,accept.Space(5)).Space(6);
        body.Children.Insert(7,Stack(proposal, button.Space(6),list.Space(5)));
        refresh.Add(() =>
        {
            var g = r.Grid!;
            var p = r.Config;
            var basket = r.Basket;
            var lines = basket?.Levels ?? [];
            var live = lines.Where(s => s.Live?.Id != null).ToArray();
            details.Text = $"{r.Side}  ·  {Num(p.Notional)} USDT  ·  {Num(p.Offset)}–{Num(g.Far)}%  ·  {g.Count} ур.\n" +
                $"{ModeName(g.Mode)}  ·  порог {Num(p.Threshold)}%";
            range.Text = lines.Length == 0 ? "—" : $"{Num(lines[0].Level.Price)} … {Num(lines[^1].Level.Price)}";
            var value = live.Sum(s => s.Remaining * s.Level.Price * s.Live!.Multiplier);
            amount.Text = $"{live.Length} ур.  ·  {Num(value)} USDT";
            decimal total = r.FilledValue + r.PreviousValue;
            fills.Text = $"{Num(total)} USDT  ·  {total * 100 / p.Notional:0.##}% номинала";
            proposal.Visibility = r.Suggested == null ? Visibility.Collapsed : Visibility.Visible;
            if (r.Suggested is { } plan)
                question.Text = $"Можно распределить {Num(plan.Actual)} USDT на {plan.Levels.Length} ур. по всему диапазону. Ждём подтверждения.";
            button.Visibility = lines.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            button.Content = $"{(expanded ? "⌄" : "›")}  Уровни   {lines.Count(s => s.Remaining == 0)}/{lines.Length} исполнено";
            list.Visibility = expanded && lines.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!expanded) return;
            string Describe(GridSlot slot)
            {
                var state = slot.Error ?? (slot.Remaining == 0 ? "Исполнено" :
                    slot.Live is { Canceling: true } ? "Снятие" : slot.Live is { Id: null } ? "Сверка" :
                    slot.Live != null ? "На бирже" : r.Intent == Intent.Run ? "Ожидание" : "Снято");
                return $"№{slot.Level.Index + 1}  {Num(slot.Level.Price)}  ·  {slot.Executed}/{slot.Level.Size} контр.\n{state}";
            }
            levelText.Text = string.Join("\n\n",lines.Select(Describe));
        });
    }
}
