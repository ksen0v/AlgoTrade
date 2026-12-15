namespace AlgoTrade;

public partial class MainWindow
{
    private static string ExitTitle(ExitOptions exit)
    {
        string when = exit.Percent switch { 0 => "С первой сделки", 100 => "После полного набора", _ => $"От {Num(exit.Percent)}% номинала" };
        return when + (exit.Method == ExitMethod.Market ? " → по рынку" : " → лимитка по спреду");
    }

    private static (StackPanel Panel, Func<ExitOptions?> Read) ExitEditor(ExitOptions? initial)
    {
        var enable = new CheckBox { Content = "Добавить выход после исполнения", IsChecked = initial != null };
        var percent = new TextBox { Text = initial is { Percent: > 0 and < 100 } ? Num(initial.Percent) : "10", MaxLength = 9 };
        var field = Field("Порог от общего номинала, %",percent);
        int selected = initial?.Percent switch { null or 0 => 0, 100 => 2, _ => 1 };
        bool market = initial?.Method == ExitMethod.Market;
        var triggers = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
        var hint = LabelText("",11,"muted").Space(6);
        void Change(int index)
        {
            selected = index;
            for (int i = 0; i < triggers.Children.Count; ++i)
            {
                var b = (Button)triggers.Children[i];
                b.BorderBrush = ColorOf(i == selected ? "accent" : "line");
                b.Background = i == selected ? new SolidColorBrush(Color.FromRgb(60,40,65)) : ColorOf("field");
                b.Foreground = ColorOf(i == selected ? "pink" : "ink");
            }
            field.Visibility = selected == 1 ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = (selected == 2 ? "Закрываем весь объём после полного набора. " :
                "Входы остаются. После срабатывания закрываем и новые исполнения. ") +
                (market ? "Возможно проскальзывание." : "Продажа по ask, покупка по bid до исполнения.");
        }
        foreach (var (name,i) in new[] { ("Любая часть",0),("По порогу",1),("Весь объём",2) })
        {
            var b = Btn(name,() => Change(i));
            b.FontSize = 11;
            b.Padding = new(1,3,1,3);
            triggers.Children.Add(b.Space(right:2));
        }
        var method = Choice("По рынку","Вести по спреду", !market, second => { market = !second; Change(selected); });
        var options = Stack(LabelText("Когда начать выход",12,"muted",true).Space(7,0,0,4),triggers,field,
            LabelText("Как закрывать позицию",12,"muted",true).Space(7,0,0,4),method,hint);
        void Show() => options.Visibility = enable.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        enable.Checked += (_,_) => Show();
        enable.Unchecked += (_,_) => Show();
        Show();
        ExitOptions? Read()
        {
            if (enable.IsChecked != true) return null;
            decimal threshold = selected == 0 ? 0 : selected == 2 ? 100 : Parse(percent);
            if (selected == 1 && (threshold <= 0 || threshold >= 100))
                throw new Rejected("Задайте порог выхода больше 0 и меньше 100%.");
            return new(market ? ExitMethod.Market : ExitMethod.Follow,threshold);
        }
        return (Stack(enable,options).Space(5),Read);
    }

    private void AddExitView(StackPanel body, Rule r, ExitOptions exit)
    {
        var state = LabelText("",12);
        var note = LabelText("",11,"pink");
        body.Children.Insert(body.Children.Count - 4, Stack(LabelText(ExitTitle(exit),12,"pink",true),
            state.Space(3),note).Space(7));
        refresh.Add(() =>
        {
            var e = r.Closing;
            note.Text = e?.Problem ?? "";
            state.Text = e == null ? "" : $"Закрыто {e.Closed + e.Netted} из {e.Opened} контр." +
                (e.Netted > 0 ? $" · зачтено {e.Netted}" : "") +
                (e.Live is { } o ? $"  ·  {o.Size - o.Seen} " + (o.Canceling ? "снимаем" : o.Id == null ? "сверяем" :
                    o.MarketExit ? "по рынку" : $"по {Num(o.Price)}") :
                r.Intent != Intent.Run ? "" : e.Triggered ? "  ·  выход активен" : "  ·  ждём условие");
        });
    }
}
