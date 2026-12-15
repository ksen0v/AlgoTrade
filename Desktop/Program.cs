global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.IO;
global using System.Threading.Tasks;
global using System.Globalization;
global using System.Windows;
global using System.Windows.Controls;
global using System.Windows.Input;
global using System.Windows.Media;
global using AlgoTrade.Core;
global using AlgoTrade.KuCoin;
global using static AlgoTrade.UI;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Velopack;

namespace AlgoTrade;

public sealed class Profile
{
    public string Name { get; set; } = "KuCoin Futures";
    public string? Uid { get; set; }
    public Credentials? Keys { get; set; }
    public List<Card> Cards { get; set; } = [];
    public bool Enabled { get; set; } = true;
    [JsonIgnore] public Exchange? Api { get; set; }
    [JsonIgnore] public bool Verified { get; set; }
    [JsonIgnore] public bool Connecting { get; set; }
    [JsonIgnore] public bool Hedge { get; set; }
    [JsonIgnore] public string State { get; set; } = "Отключено";
    [JsonIgnore] public bool Active => Cards.Any(c => c.Rules.Any(r => r.Locked));
}
public sealed class Workspace
{
    public List<Profile> Profiles { get; set; } = [new()];
    public HashSet<string> Favorites { get; set; } = [];
    public int Selected { get; set; }
    public bool SystemAlerts { get; set; } = true;
    public bool LocalAlerts { get; set; } = true;
    public int Sound { get; set; }
}

internal sealed class Vault : IDisposable
{
    private readonly FileStream lease;
    private readonly string path;
    public Workspace Data { get; }
    public Vault(string folder)
    {
        Directory.CreateDirectory(folder);
        path = Path.Combine(folder, "state.dpapi");
        lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!File.Exists(path))
        {
            if (File.Exists(path + ".bak") || File.Exists(path + ".tmp"))
                throw new InvalidDataException();
            Data = new();
            return;
        }
        byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try { Data = JsonSerializer.Deserialize<Workspace>(clear) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public void Save()
    {
        try
        {
            byte[] clear = JsonSerializer.SerializeToUtf8Bytes(Data);
            byte[] cipher;
            try { cipher = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(clear); }
            using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(cipher);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(path + ".tmp", path, path + ".bak");
            else File.Move(path + ".tmp", path);
        }
        catch (Exception ex) { throw new StorageFailure(ex); }
    }
    public void Dispose() => lease.Dispose();
}

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AlgoTrade;component/Theme.xaml", UriKind.Relative) });
        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            if (app.MainWindow is MainWindow main) main.Freeze();
            MessageBox.Show((e.Exception is StorageFailure ? "Ошибка сохранения состояния." : "Непредвиденная ошибка.") +
                " Работа остановлена. Проверьте оставшиеся заявки на KuCoin.", "AlgoTrade", MessageBoxButton.OK, MessageBoxImage.Error);
            app.Shutdown(1);
        };
        try
        {
            using var store = new Vault(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlgoTrade.Data"));
            var main = new MainWindow(store);
            return app.Run(main);
        }
        catch (Exception e) when (e is IOException or CryptographicException or JsonException or UnauthorizedAccessException)
        {
            MessageBox.Show("AlgoTrade уже запущен или хранилище недоступно. Проверьте трей и папку %LOCALAPPDATA%\\AlgoTrade.Data. Состояние не сброшено.", "AlgoTrade");
            return 1;
        }
    }
}
