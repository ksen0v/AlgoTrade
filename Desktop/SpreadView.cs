namespace AlgoTrade;

public partial class MainWindow
{
    private Border SpreadForm(Card card, Rule? rule)
    {
        var settings = rule?.Spread ?? new SpreadOptions { Pair = SpreadOptions.DefaultPair(card.Symbol) };
        var amount = new TextBox { Text = Num(rule?.Config.Notional ?? 100) };
        var distance = new TextBox { Text = Num(rule?.Config.Offset ?? .3m) };
        var window = new TextBox { Text = Num(settings.ReturnSeconds) };
        var tolerance = new TextBox { Text = Num(settings.Tolerance) };
        var pair = new TextBox { Text = settings.Pair, CharacterCasing = CharacterCasing.Upper };
        var spot = settings.Market == BinanceMarket.Spot;
        var limit = new CheckBox { Content = "Закрывать лимиткой внутри спреда", IsChecked = settings.AutoLimit };
        var marketExit = new CheckBox { Content = "При невозврате закрыть остаток по рынку", IsChecked = settings.MarketOnTimeout };
        var error = LabelText("",12,"red");
        var save = Btn("Готово", () =>
        {
            if (rule?.Locked == true) return;
            try
            {
                var config = new Parameters(Direction.Long,Parse(amount),Parse(distance),.5m,Partial.Remainder,true,null);
                config.Validate();
                var options = new SpreadOptions
                {
                    Pair = pair.Text.Trim().ToUpperInvariant(),
                    Market = spot ? BinanceMarket.Spot : BinanceMarket.Futures,
                    ReturnSeconds = Parse(window), Tolerance = Parse(tolerance),
                    AutoLimit = limit.IsChecked == true, MarketOnTimeout = marketExit.IsChecked == true
                };
                options.Validate();
                if (rule == null) card.Rules.Add(new() { Config = config, Spread = options });
                else
                {
                    rule.Config = config;
                    rule.Spread = options;
                    rule.ResetCycle();
                    rule.Status = "Остановлена";
                }
                vault.Save();
                Render();
            }
            catch (Rejected e) { error.Text = e.Message; }
        }, true);
        save.HorizontalAlignment = HorizontalAlignment.Right;
        var body = Stack(
            Ends(LabelText("Сбор спреда",15,"ink",true),Icon("\uE711","Закрыть",ClosePopup,true)),
            LabelText("Лонг и шорт · по одной заявке на тик перед зоной ликвидности KuCoin.",12,"muted").Space(7),
            Pair(Field("На сторону, USDT",amount), Field("Мин. отступ, %",distance)),
            LabelText("Защита Binance",13,"ink",true).Space(14),
            Pair(Field("Пара USDT",pair),Stack(LabelText("Рынок",12,"muted",true).Space(10,0,0,4),
                Choice("Futures","Spot",spot,v => spot = v))),
            LabelText("Порог импульса зависит от волатильности пары. Для возобновления нужны 5 с стабильных цен.",12,"muted").Space(7),
            LabelText("После первого исполнения",13,"ink",true).Space(14),
            LabelText("Сигнал и снятие обоих входов. По умолчанию позицию закрываете вы.",12,"muted").Space(5),
            limit.Space(9),
            LabelText("Лимитка следует за спредом и ждёт свободного тика.",12,"muted").Space(3),
            Pair(Field("Окно возврата, с",window),Field("Допуск, %",tolerance)),
            LabelText("Если цена не вернулась к середине спреда до прострела, прозвучит срочный сигнал.",12,"muted").Space(7),
            marketExit.Space(9),
            LabelText("Возможны проскальзывание и убыток. После подтверждения закрытия входы возобновятся.",12,"pink").Space(6),
            error.Space(5),save.Space(5));
        var box = Box(body,"surface",14,11);
        box.Width = 380;
        box.BorderBrush = ColorOf("muted");
        return box;
    }

    private static void ShowSpread(Rule rule, Engine? engine, TextBlock details, TextBlock buy, TextBlock sell,
        TextBlock reference, TextBlock filled)
    {
        var s = rule.Spread!;
        details.Text = $"{Num(rule.Config.Notional)} USDT на сторону · от {Num(rule.Config.Offset)}%\n" +
            (s.AutoLimit ? "Лимитка внутри спреда" : "Ручной выход") +
            (s.MarketOnTimeout ? " · рынок при невозврате" : " · алерт при невозврате");
        string Prices(SpreadLeg? leg)
        {
            string zone = rule.Locked && leg?.Zone is { } z ? Num(z.Start) : "—";
            string entry = leg?.Entry is { } o ? (o.Id == null ? "… " : "") + Num(o.Price) : "—";
            return $"{zone} / {entry}";
        }
        buy.Text = Prices(rule.Capture?.Long);
        sell.Text = Prices(rule.Capture?.Short);
        reference.Text = $"{s.Market} · {s.Pair}" + (rule.Locked && engine != null
            ? $" · {engine.Guard.Threshold:0.##}%/с" + (engine.SpreadPause is { } pause ? "\n" + pause : "") : "");
        string Line(string name, SpreadLeg? leg)
        {
            var exit = leg?.Exit;
            var live = exit?.Live;
            return $"{name} {exit?.Opened ?? 0} · остаток {exit?.Remaining ?? 0}" +
                (live == null ? "" : live.MarketExit ? " · рынок" : $" · выход {Num(live.Price)}");
        }
        filled.Text = Line("Лонг",rule.Capture?.Long) + "\n" + Line("Шорт",rule.Capture?.Short) +
            $"\n{rule.Filled} контр. · {Num(rule.FilledValue)} USDT";
    }
}
