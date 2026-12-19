using System.Media;
using Forms = System.Windows.Forms;
using Velopack;
using Velopack.Sources;

namespace AlgoTrade;

public partial class MainWindow
{
    private bool draining, prompt;
    private UpdateManager? updating;
    private VelopackAsset? target;

    private void SetupTray()
    {
        tray.Text = "AlgoTrade";
        tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application;
        tray.Visible = true;
        tray.DoubleClick += (_, _) => RestoreWindow();
        tray.BalloonTipClicked += (_, _) => RestoreWindow();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть AlgoTrade", null, (_, _) => RestoreWindow());
        menu.Items.Add("Выйти", null, (_, _) => { RestoreWindow(); ExitPrompt(); });
        tray.ContextMenuStrip = menu;
        Application.Current.Exit += (_, _) =>
        {
            timer.Stop();
            StopSpreadFeeds();
            tray.Visible = false;
            tray.Dispose();
            foreach (var profile in data.Profiles) profile.Api?.Dispose();
        };
    }

    private void RestoreWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private static void Play(int sound)
    {
        switch (sound)
        {
            case 0: SystemSounds.Asterisk.Play(); break;
            case 1: SystemSounds.Exclamation.Play(); break;
            case 2: SystemSounds.Hand.Play(); break;
        }
    }

    private async void Notify(string message, bool urgent = false)
    {
        Play(urgent ? 2 : data.Sound);
        if (data.SystemAlerts || urgent)
            tray.ShowBalloonTip(7000, "AlgoTrade", message, urgent ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
        if (!data.LocalAlerts && !urgent) return;
        var banner = Box(LabelText(message,13,urgent ? "red" : "ink"),"surface",14).Space(6);
        banner.BorderBrush = ColorOf(urgent ? "red" : "pink");
        Banners.Children.Add(banner);
        await Task.Delay(9000);
        Banners.Children.Remove(banner);
    }

    private Engine GetEngine(Profile profile, Card c, Rule r)
    {
        if (!engines.TryGetValue(r, out var engine))
        {
            engine = new Engine(c,r,profile.Api!,vault.Save,
                (reason,urgent) => Notify($"{profile.Name} · {c.Symbol} · {r.Side}\n{reason}",urgent));
            engines.Add(r, engine);
        }
        return engine;
    }

    private void Pulse()
    {
        if (!loading && DateTimeOffset.UtcNow > marketAt) FetchMarket();
        foreach (var p in data.Profiles)
        {
            if (p.Keys == null || !p.Enabled) continue;
            p.Api ??= new Exchange(p.Keys);
            if (!p.Verified && !p.Connecting && DateTimeOffset.UtcNow >= retryAt.GetValueOrDefault(p))
                _ = Verify(p);
            var active = p.Cards.Where(c => c.Rules.Any(r => r.Locked)).ToArray();
            p.Api.Watch(active.Where(c => p.Verified && c.Rules.Any(r => r.Intent == Intent.Run)).Select(c => c.Symbol),
                (symbol,id) =>
                {
                    foreach (var card in p.Cards.Where(c => symbol == null || c.Symbol == symbol))
                    foreach (var rule in card.Rules)
                        if (string.IsNullOrEmpty(id) || (rule.Spread == null
                            ? rule.Order?.Id == null || rule.Order.Id == id || rule.Closing?.Live?.Id == id
                            : rule.ActiveOrders.Any(o => o.Id == null || o.Id == id)))
                        {
                            var engine = engines.GetValueOrDefault(rule);
                            engine?.Invalidate(symbol == null, id);
                            if (rule.Spread != null && engine != null) Advance(engine,null);
                        }
                }, notice =>
                {
                    foreach (var card in p.Cards.Where(c => c.Symbol == notice.Symbol))
                    foreach (var rule in card.Rules.Where(r => r.Spread != null))
                        engines.GetValueOrDefault(rule)?.OnOrder(notice);
                });
            foreach (var c in active)
            foreach (var r in c.Rules.Where(r => r.Locked))
            {
                if (p.Verified || r.Intent is Intent.Stop or Intent.Observe || r.HasOrders)
                    Advance(GetEngine(p,c,r),p.Api.Latest(c.Symbol));
                if (r.Intent == Intent.Run && p.Api.FeedError is { } error && r.Order?.Canceling != true) r.Status = error;
            }
        }
        WatchSpreadFeeds();
        Refresh();
        if (draining && !data.Profiles.Any(p => p.Active) && !engines.Values.Any(e => e.Busy)) Quit();
    }

    private static async void Advance(Engine engine, Book? book) => await engine.Tick(book);

    private async Task Verify(Profile p)
    {
        if (p.Connecting) return;
        p.Connecting = true;
        p.State = "Проверка прав…";
        try
        {
            p.Api ??= new(p.Keys);
            var account = await p.Api.Verify();
            if (p.Uid != account.Uid) throw new Rejected("Ключ другого аккаунта. Добавьте отдельный профиль.");
            p.Verified = true;
            p.Hedge = account.Hedge;
            p.State = account.Hedge ? "Подключено · Classic · Hedge" : "Подключено · Classic · One-Way";
        }
        catch (Exception ex)
        {
            p.Verified = false;
            p.State = Problem(ex);
            retryAt[p] = DateTimeOffset.UtcNow.AddSeconds(30);
        }
        finally { p.Connecting = false; }
    }

    private bool Confirm(string message) => MessageBox.Show(this,message,"AlgoTrade",MessageBoxButton.YesNo,
        MessageBoxImage.Warning,MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Toggle(Card c, Rule r)
    {
        var p = Selected;
        if (r.Locked)
        {
            GetEngine(p,c,r).Stop();
            Refresh();
            return;
        }
        if (draining || !p.Verified || p.Api == null)
        {
            MessageBox.Show(this,"Сначала подключите профиль с правами Futures в настройках. " + p.State,"AlgoTrade");
            return;
        }
        var config = r.Config;
        var caution = r.Grid?.Mode == GridPartial.Refill
            ? "\nПри перестановке сетка добавит полный номинал сверх исполненного. Рост позиции не ограничен."
            : config.Partial == Partial.NewOrder ? "\nКаждое частичное исполнение может наращивать позицию на новый номинал." : "";
        var details = r.Grid is { } grid
            ? $"Сетка · {grid.Count} ур. от {Num(config.Offset)} до {Num(grid.Far)}%. {ModeName(grid.Mode)}.\nПорог {Num(config.Threshold)}%. Отклонённые заявки повторяем на тех же уровнях."
            : $"Отступ {Num(config.Offset)}%.";
        if (c.Rules.Any(x => x.Locked) && c.OneWay == p.Hedge)
        {
            MessageBox.Show(this, "На KuCoin изменился режим позиции. Сначала остановите другие правила контракта.", "AlgoTrade");
            return;
        }
        caution += p.Hedge ? "\nHedge · лонг и шорт независимы." :
            "\nOne-Way · встречные входы могут закрыть и перевернуть общую позицию.";
        if (r.Exit is { } exit) caution += $"\nВыход · {ExitTitle(exit)}. Только сокращение позиции. Остальные входы остаются." +
            (exit.Method == ExitMethod.Market ? " Возможно проскальзывание." : "");
        if (r.Spread is { } spread)
        {
            details = $"На каждую сторону по {Num(config.Notional)} USDT. Минимальный отступ {Num(config.Offset)}%.";
            caution += $"\nЗащита Binance {spread.Market} · {spread.Pair}. " +
                $"Возврат за {Num(spread.ReturnSeconds)} с с допуском {Num(spread.Tolerance)}%.\n" +
                (spread.AutoLimit ? "Выход лимиткой внутри спреда." : "Ручной выход.") +
                (spread.MarketOnTimeout ? " При невозврате — рыночное закрытие с возможным проскальзыванием." : " При невозврате — срочный сигнал.") +
                "\nБиржа объединяет позиции. Избегайте одновременных сделок на этом контракте.";
        }
        if (config.Repeat) caution += "\nПосле закрытия позиции вход повторится.";
        if (!Confirm($"Запустить реальную торговлю?\n\n{p.Name} · {c.Symbol} · {r.Side} · {Num(config.Notional)} USDT\n" +
            $"KuCoin применит {c.Margin} и плечо {c.Leverage}× к контракту. {details}{caution}\n" +
            "Активное правило продолжит работу в трее и после восстановления связи или сбоя.")) return;
        if (data.Profiles.Where(other => other != p && other.Uid == p.Uid)
            .SelectMany(other => other.Cards).Any(other => other.Symbol == c.Symbol &&
                (other.Margin != c.Margin || other.Leverage != c.Leverage) && other.Rules.Any(rule => rule.Locked)))
        {
            MessageBox.Show(this, "В другом профиле этого аккаунта уже работает правило с иным плечом или режимом маржи.", "AlgoTrade");
            return;
        }
        if (!draining && !r.Locked)
        {
            c.OneWay = !p.Hedge;
            GetEngine(p,c,r).Start();
        }
        Refresh();
    }

    private void ExitPrompt(UpdateManager? manager = null, VelopackAsset? asset = null)
    {
        if (prompt || exiting || draining) return;
        if (!data.Profiles.Any(p => p.Active) && manager == null) { Quit(); return; }
        prompt = true;
        var body = Stack();
        var dialog = Dialog(this, manager == null ? "Выход из AlgoTrade" : "Установка обновления",520,body);
        var lines = data.Profiles.SelectMany(p => p.Cards.SelectMany(c => c.Rules.Where(r => r.Locked)
            .SelectMany(r => r.ActiveOrders.Select(o => $"{p.Name} · {c.Symbol} · {r.Side} · " +
                $"{(o.ExitSide != null ? "Выход" : "Вход")} · {o.Size-o.Seen} контр. · {(o.MarketExit ? "рынок" : Num(o.Price))} · {o.Id ?? o.ClientId}")
                .DefaultIfEmpty($"{p.Name} · {c.Symbol} · {r.Side} · {r.Status}")))).ToList();
        body.Children.Add(LabelText(lines.Count == 0 ? "Перезапустить AlgoTrade для обновления?" : "Активные правила и возможные заявки",16,"ink",true));
        if (lines.Count > 0) body.Children.Add(Box(LabelText(string.Join("\n\n",lines))).Space(12));
        body.Children.Add(LabelText("При снятии дождёмся подтверждения в трее. Открытые позиции останутся на бирже.",13,"muted").Space(12));
        body.Children.Add(Btn(manager == null ? "Снять заявки и выйти" : "Остановить правила и обновить", () =>
        {
            draining = true;
            updating = manager;
            target = asset;
            foreach (var profile in data.Profiles)
            foreach (var c in profile.Cards)
            foreach (var r in c.Rules.Where(r => r.Locked)) GetEngine(profile,c,r).Stop();
            dialog.Close();
            Hide();
            tray.Text = "AlgoTrade · ожидание снятия заявок";
        },true).Space(14));
        if (manager == null)
        {
            body.Children.Add(Btn("Выйти с активными заявками", () =>
            {
                if (data.Profiles.Any(p => p.Cards.Any(c => c.Rules.Any(r => r.Intent == Intent.Stop)))) return;
                foreach (var profile in data.Profiles)
                foreach (var c in profile.Cards)
                foreach (var r in c.Rules.Where(r => r.Locked)) GetEngine(profile,c,r).Detach();
                dialog.Close();
                Quit();
            }).Space(7));
            body.Children[^1].IsEnabled = !data.Profiles.Any(p => p.Cards.Any(c => c.Rules.Any(r => r.Intent == Intent.Stop)));
            body.Children.Add(LabelText("Без снятия заявки останутся на бирже. При следующем открытии будет только сверка, без перестановок.",12,"pink").Space(6));
        }
        body.Children.Add(Btn("Остаться", dialog.Close).Space(9));
        dialog.ShowDialog();
        prompt = false;
    }

    private void Quit()
    {
        vault.Save();
        exiting = true;
        tray.Visible = false;
        if (updating != null && target != null)
        {
            try { updating.ApplyUpdatesAndRestart(target); }
            catch
            {
                exiting = draining = false;
                updating = null;
                tray.Visible = true;
                RestoreWindow();
                Notify("Не удалось перезапустить приложение для обновления.",true);
                return;
            }
        }
        Application.Current.Shutdown();
    }
}
