using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace AlgoTrade;

public partial class MainWindow
{
    private void Preferences()
    {
        var root = Stack();
        var dialog = Dialog(this,"Настройки",570,root);
        var page = Stack();
        var refreshState = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        string last = "";
        string States() => string.Join("|", data.Profiles.Select(p => p.State + p.Active));
        refreshState.Tick += (_,_) =>
        {
            if (page.Tag is true && root.IsEnabled && States() != last) Connections();
        };
        dialog.Closed += (_,_) => refreshState.Stop();
        refreshState.Start();
        var tabs = Row();
        root.Children.Add(tabs);
        root.Children.Add(page.Space(15));
        void Tab(string name, Action build)
        {
            Button button = null!;
            button = Btn(name, () =>
            {
                foreach (Button b in tabs.Children) b.BorderBrush = ColorOf("line");
                button.BorderBrush = ColorOf("accent");
                page.Children.Clear();
                page.Tag = false;
                build();
            }).Space(right:5);
            tabs.Children.Add(button);
        }

        void Connections()
        {
            page.Children.Clear();
            page.Tag = true;
            last = States();
            page.Children.Add(LabelText("Подключения",17,"ink",true));
            foreach (var p in data.Profiles.Where(p => p.Keys != null))
            {
                var state = LabelText(p.State,12,p.Verified ? "green" : "red").Space(5);
                var edit = Icon("\uE713","Изменить профиль", () => EditProfile(p));
                var connect = Btn(p.Verified ? "Отключить" : "Подключить", async () =>
                {
                    if (p.Connecting) return;
                    if (p.Verified)
                    {
                        if (p.Active) return;
                        p.Enabled = p.Verified = false;
                        p.State = "Отключено";
                        Release(p);
                    }
                    else
                    {
                        p.Enabled = true;
                        state.Text = "Проверка прав…";
                        await Verify(p);
                    }
                    vault.Save();
                    Connections();
                });
                edit.IsEnabled = !p.Connecting && (!p.Active || !p.Verified);
                connect.IsEnabled = !p.Connecting && !(p.Verified && p.Active);
                var remove = Icon("\uE74D","Удалить профиль", () =>
                {
                    if (p.Active || p.Connecting ||
                        MessageBox.Show(dialog,"Удалить профиль и все его остановленные правила?","AlgoTrade",MessageBoxButton.YesNo,
                            MessageBoxImage.Warning,MessageBoxResult.No) != MessageBoxResult.Yes) return;
                    Release(p);
                    data.Profiles.Remove(p);
                    if (data.Profiles.Count == 0) data.Profiles.Add(new());
                    data.Selected = 0;
                    vault.Save();
                    Render();
                    Connections();
                });
                remove.IsEnabled = !p.Active && !p.Connecting;
                var box = Box(Stack(Ends(Brand(p.Name),Row(connect,edit.Space(left:5),remove.Space(left:5))),state));
                if (p.Verified) box.BorderBrush = ColorOf("green");
                page.Children.Add(box.Space(9));
            }
            if (data.Profiles.All(p => p.Keys == null)) page.Children.Add(LabelText("Подключений пока нет",13,"muted").Space(13));
            page.Children.Add(Btn("+   Добавить подключение", () => EditProfile(null)).Space(12));
            page.Children.Add(LabelText("KuCoin Futures · Classic. One-Way объединяет сделки в одну позицию, Hedge ведёт лонг и шорт отдельно. Режим задаётся в KuCoin → Preferences → Position Mode.",12,"muted").Space(12));
            var quit = Btn("Выйти из AlgoTrade", () => { dialog.Close(); ExitPrompt(); });
            quit.HorizontalAlignment = HorizontalAlignment.Right;
            page.Children.Add(quit.Space(16));
        }

        void EditProfile(Profile? current)
        {
            page.Children.Clear();
            page.Tag = false;
            var name = new TextBox { Text = current?.Name ?? "KuCoin Futures", MaxLength = 24 };
            var key = new PasswordBox { MaxLength = 256 };
            var secret = new PasswordBox { MaxLength = 256 };
            var pass = new PasswordBox { MaxLength = 256 };
            var v2 = current?.Keys?.Version == 2;
            var state = LabelText("",12,"pink");
            Button submit = null!;
            submit = Btn("Подключить", async () =>
            {
                var label = name.Text.Trim();
                if (label.Length == 0 || data.Profiles.Any(x => x != current && x.Keys != null &&
                    string.Equals(x.Name,label,StringComparison.OrdinalIgnoreCase)))
                { state.Text = "Укажите уникальное название профиля."; return; }
                var keys = new Credentials { Key = key.Password.Trim(), Secret = secret.Password.Trim(), Passphrase = pass.Password, Version = v2 ? 2 : 3 };
                if (current?.Keys != null && keys.Key == "" && keys.Secret == "" && keys.Passphrase == "")
                    keys = current.Keys;
                if (keys.Key == "" || keys.Secret == "" || keys.Passphrase == "")
                { state.Text = "Заполните все три поля API."; return; }
                root.IsEnabled = false;
                state.Text = "Проверяю Classic и права Futures…";
                var api = new Exchange(keys);
                try
                {
                    var account = await api.Verify();
                    if (!dialog.IsVisible) { api.Dispose(); return; }
                    if (current != null && current.Uid != account.Uid)
                        throw new Rejected("Для другого аккаунта добавьте отдельное подключение.");
                    var p = current ?? data.Profiles.FirstOrDefault(x => x.Keys == null) ?? new Profile();
                    if (p.Cards.Any(c => c.Rules.Any(r => engines.GetValueOrDefault(r)?.Busy == true)))
                        throw new Rejected("Дождитесь окончания сверки и повторите.");
                    Release(p);
                    if (!data.Profiles.Contains(p)) data.Profiles.Add(p);
                    p.Keys = keys;
                    p.Api = api;
                    p.Uid = account.Uid;
                    p.Name = label;
                    p.Enabled = p.Verified = true;
                    p.Hedge = account.Hedge;
                    p.State = account.Hedge ? "Подключено · Classic · Hedge" : "Подключено · Classic · One-Way";
                    data.Selected = data.Profiles.IndexOf(p);
                    vault.Save();
                    Render();
                    PanelOpen(true);
                    Connections();
                }
                catch (Exception ex) when (ex is not StorageFailure)
                {
                    api.Dispose();
                    state.Text = Problem(ex);
                    state.Foreground = ColorOf("red");
                }
                finally { root.IsEnabled = true; }
            },true);
            var form = Stack(Brand("KuCoin Futures"), Field("Название профиля",name), Field("API Key",key),
                Field("API Secret",secret), Field("API Passphrase",pass),
                LabelText("Версия ключа API",12,"muted").Space(10,0,0,5),Choice("3","2",v2,v => v2=v),
                LabelText("Разрешения General и Futures. Вывод средств не требуется. Проверка не размещает ордер. Секреты зашифрованы для текущего пользователя Windows." +
                    (current == null ? "" : " Оставьте три поля API пустыми, чтобы сохранить ключ."),12,"muted").Space(10),
                state.Space(8),Pair(Btn("Отмена",Connections),submit).Space(8));
            page.Children.Add(Box(form,"panel",13));
        }

        void Alerts()
        {
            var win = new CheckBox { Content = "Уведомления Windows", IsChecked = data.SystemAlerts };
            var local = new CheckBox { Content = "Оповещения в приложении", IsChecked = data.LocalAlerts };
            win.Click += (_,_) => { data.SystemAlerts = win.IsChecked == true; vault.Save(); };
            local.Click += (_,_) => { data.LocalAlerts = local.IsChecked == true; vault.Save(); };
            page.Children.Add(Stack(LabelText("Уведомления",17,"ink",true),win,local,LabelText("Звук",14,"muted",true).Space(15)));
            var choices = new[] { "Информация", "Предупреждение", "Ошибка", "Без звука" };
            for (int i = 0; i < choices.Length; i++)
            {
                int index = i;
                page.Children.Add(Btn((i == data.Sound ? "✓  " : "") + choices[i], () =>
                {
                    data.Sound = index;
                    vault.Save();
                    Play(index);
                    page.Children.Clear();
                    Alerts();
                }).Space(6));
            }
            page.Children.Add(LabelText("После трёх неудачных попыток снятия включается аварийный сигнал независимо от настроек приложения.",12,"muted").Space(12));
        }
        void Updates()
        {
            const string address = "https://github.com/ksen0v/AlgoTrade";
            var version = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
            var status = LabelText("Доступная версия ещё не проверена.",13,"muted").Space(10);
            var manager = new UpdateManager(new GithubSource(address, null, false));
            UpdateInfo? candidate = null;
            Button check = null!;
            check = Btn("Проверить обновления", async () =>
            {
                check.IsEnabled = false;
                try
                {
                    if (!manager.IsInstalled)
                    {
                        status.Text = "Для автообновления установите приложение через Setup.exe.";
                        return;
                    }
                    if (candidate == null)
                    {
                        status.Text = "Проверка стабильных выпусков…";
                        candidate = await manager.CheckForUpdatesAsync();
                        status.Text = candidate == null ? "Установлена последняя стабильная версия." :
                            $"Доступна версия {candidate.TargetFullRelease.Version}";
                        if (candidate != null) check.Content = "Скачать и установить";
                    }
                    else
                    {
                        status.Text = "Загрузка обновления…";
                        await manager.DownloadUpdatesAsync(candidate, progress => Dispatcher.InvokeAsync(() => status.Text = $"Загружено {progress}%"));
                        if (!dialog.IsVisible) return;
                        dialog.Close();
                        ExitPrompt(manager,candidate.TargetFullRelease);
                    }
                }
                catch { status.Text = "Не удалось получить обновление. Проверьте сеть и доступность GitHub Releases."; }
                finally { check.IsEnabled = true; }
            },true);
            page.Children.Add(Stack(LabelText("Обновления",17,"ink",true),LabelText("Текущая версия " + version).Space(12),status,
                check.Space(12),LabelText("Источник  ·  github.com/ksen0v/AlgoTrade/releases",12,"muted").Space(15)));
        }
        Tab("Подключения", Connections);
        Tab("Уведомления", Alerts);
        Tab("Обновления", Updates);
        ((Button)tabs.Children[0]).BorderBrush = ColorOf("accent");
        Connections();
        dialog.ShowDialog();
    }

    private void Release(Profile profile)
    {
        profile.Api?.Dispose();
        profile.Api = null;
        foreach (var card in profile.Cards)
            foreach (var rule in card.Rules) engines.Remove(rule);
    }
}
