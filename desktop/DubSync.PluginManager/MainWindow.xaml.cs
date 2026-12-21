using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DubSync.PluginManager.Core;
using Microsoft.Win32;

namespace DubSync.PluginManager;

public sealed record RepositoryRow(string Address, string Status, Brush StatusColor);

/// <summary>One dub for one game (or an installed game without a dub).</summary>
public sealed class GameRow : INotifyPropertyChanged
{
    public static readonly Brush Good = Brush("#8FF0C0"), Bad = Brush("#FF9AA2"), Neutral = Brush("#C4D4EE");

    public CatalogDub? Dub { get; init; }
    public InstalledGame? Game { get; init; }
    public string? Root { get; init; }
    public string? InstalledVersion { get; set; }
    public bool IsBusy { get; private set; }
    public double Progress { get; private set; }
    public string Message { get; private set; } = "";
    public Brush MessageColor { get; private set; } = Good;

    public bool HasDub => Dub is not null;
    public bool HasUpdate => Dub is not null && InstalledVersion is not null && InstalledVersion != Dub.Version;
    public bool IsCurrent => Dub is not null && InstalledVersion == Dub.Version;
    public string Title => Dub is { Title.Length: > 0 } ? Dub.Title : Dub?.Game.Title ?? Game?.Title ?? "";
    public string Where => Root is null ? "Jogo não encontrado neste computador" : $"{Game?.Store ?? "Pasta escolhida"} · {Root}";
    public string Details => Dub is null ? "" : $"{Dub.Language} · {Dub.Lines} fala(s) em {Dub.Files} arquivo(s) · {Size(Dub.SizeBytes)}"
        + (Dub.CreatedAt is { } date ? $" · {date.ToLocalTime():dd/MM/yyyy HH:mm}" : "");
    public string Status => IsBusy ? "Trabalhando…" : Dub is null ? "Sem dublagem" : Root is null ? "Não instalado"
        : InstalledVersion is null ? "Dublagem disponível" : IsCurrent ? "✓ Dublagem instalada" : "Atualização disponível";
    public Brush PillBackground => IsCurrent ? Brush("#0F4A35") : HasUpdate ? Brush("#5A4210") : Dub is not null && Root is not null ? Brush("#17366B") : Brush("#1A2740");
    public Brush PillForeground => IsCurrent ? Good : HasUpdate ? Brush("#FFE3A3") : Neutral;
    public string ActionLabel => HasUpdate ? "Atualizar" : "Baixar e instalar";
    public bool CanAct => !IsBusy;
    public bool CanInstall => Dub is not null && Root is not null && !IsCurrent;
    public bool CanRestore => Dub is not null && Root is not null && InstalledVersion is not null;
    public bool NeedsFolder => Dub is not null && Root is null;
    public bool HasMessage => Message.Length > 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Report(double progress)
    {
        Progress = progress;
        PropertyChanged?.Invoke(this, new(nameof(Progress)));
    }

    public void Set(bool busy, string message = "", bool failed = false)
    {
        IsBusy = busy;
        Progress = 0;
        Message = message;
        MessageColor = failed ? Bad : Good;
        PropertyChanged?.Invoke(this, new(null));
    }

    private static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1048576.0:0.#} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    private static SolidColorBrush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}

public partial class MainWindow : Window
{
    private readonly RepositoryClient _client = new();
    private readonly Settings _settings = Settings.Load();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(30) };
    private List<GameRow> _rows = [];
    private int _working;
    private bool _refreshing;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAsync();
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        Closing += (_, e) =>
        {
            if (_working == 0) return;
            e.Cancel = true;
            StatusText.Text = "Espere terminar a instalação antes de fechar.";
        };
    }

    private async Task RefreshAsync()
    {
        if (_refreshing || _working > 0) return;
        _refreshing = true;
        RefreshButton.IsEnabled = false;
        RefreshButton.Content = "Procurando…";
        StatusText.Text = "Procurando jogos na Steam e na Epic Games…";
        try
        {
            var games = await Task.Run(GameScanner.Scan);
            var repositories = new List<RepositoryRow>();
            var dubs = new List<CatalogDub>();
            foreach (var address in _settings.Repositories.ToList())
            {
                try
                {
                    var catalog = await _client.LoadAsync(address);
                    dubs.AddRange(catalog.Dubs);
                    repositories.Add(new(address, $"✓ {catalog.Dubs.Count} dublagem(ns)", GameRow.Good));
                }
                catch (Exception error) when (error is ManagerException or IOException or UnauthorizedAccessException)
                {
                    repositories.Add(new(address, error.Message, GameRow.Bad));
                }
            }
            // The first repository in the list wins when two offer the same dub.
            dubs = [.. dubs.DistinctBy(dub => dub.Id, StringComparer.OrdinalIgnoreCase)];
            var rows = new List<GameRow>();
            foreach (var dub in dubs)
            {
                var found = games.Where(game => GameScanner.Matches(dub.Game, game)).ToList();
                if (_settings.GameFolders.TryGetValue(dub.Id, out var chosen) && Directory.Exists(chosen))
                    found.Add(new(dub.Game.Title, "Pasta escolhida", "", chosen));
                foreach (var game in found) rows.Add(CreateRow(dub, game));
                if (found.Count == 0) rows.Add(new GameRow { Dub = dub });
            }
            var withDub = rows.Where(row => row.Game is not null).Select(row => row.Game!.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rows.AddRange(games.Where(game => !withDub.Contains(game.Folder)).Select(game => new GameRow { Game = game, Root = game.Folder }));
            _rows = [.. rows.OrderBy(row => row.HasUpdate ? 0 : row.Dub is null ? 3 : row.Root is null ? 2 : 1).ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase)];
            RepositoryList.ItemsSource = repositories;
            StatusText.Text = $"{games.Count} jogo(s) encontrado(s) · verificado às {DateTime.Now:HH:mm} · nova verificação a cada 30 minutos";
            ShowRows();
        }
        catch (Exception error)
        {
            StatusText.Text = $"Não consegui terminar a busca: {error.Message}";
        }
        finally
        {
            _refreshing = false;
            RefreshButton.IsEnabled = true;
            RefreshButton.Content = "↻ Procurar agora";
        }
    }

    private static GameRow CreateRow(CatalogDub dub, InstalledGame game)
    {
        string root;
        try { root = dub.Game.Subfolder.Length == 0 || game.Store == "Pasta escolhida" ? game.Folder : GamePaths.Inside(game.Folder, dub.Game.Subfolder); }
        catch (ManagerException) { return new GameRow { Dub = dub }; }
        return Directory.Exists(root)
            ? new GameRow { Dub = dub, Game = game, Root = root, InstalledVersion = PackInstaller.InstalledVersion(root, dub.Id) }
            : new GameRow { Dub = dub };
    }

    private void ShowRows()
    {
        var visible = _rows.Where(row => row.HasDub || ShowAll.IsChecked == true).ToList();
        GameList.ItemsSource = visible;
        GamesTitle.Text = $"Jogos ({visible.Count})";
        EmptyText.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _settings.Repositories.Count == 0
            ? "Adicione um repositório ao lado para ver as dublagens disponíveis para os seus jogos."
            : "Os repositórios ainda não têm dublagens. Marque a opção acima para ver todos os seus jogos.";
        ShowUpdates();
    }

    private void ShowUpdates()
    {
        var updates = _rows.Where(row => row.HasUpdate).ToList();
        UpdateBanner.Visibility = updates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateText.Text = updates.Count == 1 ? $"Atualização disponível: {updates[0].Title}"
            : $"{updates.Count} atualizações disponíveis: {string.Join(", ", updates.Select(row => row.Title))}";
        UpdateAllButton.Content = updates.Count == 1 ? "Atualizar" : "Atualizar todas";
        Title = updates.Count > 0 ? $"({updates.Count}) DubSync Plugins" : "DubSync Plugins";
    }

    private async Task InstallAsync(GameRow row)
    {
        if (row is not { Dub: { } dub, Root: { } root } || row.IsBusy || _refreshing) return;
        _working++;
        RefreshButton.IsEnabled = false;
        row.Set(true, "Baixando…");
        string? zip = null;
        try
        {
            zip = await _client.DownloadAsync(dub, Path.Combine(Path.GetTempPath(), "DubSync Plugins"), new Progress<double>(row.Report));
            row.Set(true, "Instalando…");
            var result = await PackInstaller.InstallAsync(zip, root, dub, new Progress<double>(row.Report));
            row.InstalledVersion = PackInstaller.InstalledVersion(root, dub.Id);
            var skipped = result.Skipped.Count > 0 ? $" Pulados: {string.Join("; ", result.Skipped.Take(5))}{(result.Skipped.Count > 5 ? "…" : "")}." : "";
            row.Set(false, $"Dublagem instalada em {result.Installed} arquivo(s).{skipped} Abra o jogo para ouvir.", result.Skipped.Count > 0);
        }
        catch (Exception error)
        {
            row.InstalledVersion = PackInstaller.InstalledVersion(root, dub.Id);
            row.Set(false, error is ManagerException ? error.Message : $"Não consegui instalar: {error.Message}", true);
        }
        finally
        {
            if (zip is not null)
                try { File.Delete(zip); } catch (IOException) { }
            _working--;
            RefreshButton.IsEnabled = _working == 0;
            ShowUpdates();
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e) => await InstallAsync((GameRow)((FrameworkElement)sender).DataContext);

    private async void UpdateAll_Click(object sender, RoutedEventArgs e)
    {
        UpdateAllButton.IsEnabled = false;
        try { foreach (var row in _rows.Where(row => row.HasUpdate).ToList()) await InstallAsync(row); }
        finally { UpdateAllButton.IsEnabled = true; }
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        var row = (GameRow)((FrameworkElement)sender).DataContext;
        if (row is not { Dub: { } dub, Root: { } root } || row.IsBusy) return;
        _working++;
        row.Set(true, "Devolvendo os arquivos originais…");
        try
        {
            var count = await PackInstaller.RestoreAsync(root, dub.Id);
            row.InstalledVersion = PackInstaller.InstalledVersion(root, dub.Id);
            row.Set(false, $"{count} arquivo(s) original(is) de volta.");
        }
        catch (Exception error) { row.Set(false, error.Message, true); }
        finally
        {
            _working--;
            ShowUpdates();
        }
    }

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dub = ((GameRow)((FrameworkElement)sender).DataContext).Dub!;
        var dialog = new OpenFolderDialog { Title = $"Escolha a pasta de {dub.Game.Title}" };
        if (dialog.ShowDialog(this) != true) return;
        _settings.GameFolders[dub.Id] = dialog.FolderName;
        SaveSettings();
        await RefreshAsync();
    }

    private async Task AddRepositoryAsync(string address)
    {
        address = address.Trim().Trim('"');
        try { RepositoryClient.CatalogLocation(address); }
        catch (ManagerException error)
        {
            StatusText.Text = error.Message;
            return;
        }
        if (!_settings.Repositories.Contains(address, StringComparer.OrdinalIgnoreCase)) _settings.Repositories.Add(address);
        SaveSettings();
        RepositoryBox.Clear();
        await RefreshAsync();
    }

    private void SaveSettings()
    {
        try { _settings.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { StatusText.Text = "Não consegui salvar as configurações."; }
    }

    private async void AddRepository_Click(object sender, RoutedEventArgs e) => await AddRepositoryAsync(RepositoryBox.Text);

    private async void RepositoryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await AddRepositoryAsync(RepositoryBox.Text);
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Escolha a pasta que tem o catalog.json" };
        if (dialog.ShowDialog(this) == true) await AddRepositoryAsync(dialog.FolderName);
    }

    private async void RemoveRepository_Click(object sender, RoutedEventArgs e)
    {
        _settings.Repositories.Remove(((RepositoryRow)((FrameworkElement)sender).DataContext).Address);
        SaveSettings();
        await RefreshAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void ShowAll_Click(object sender, RoutedEventArgs e) => ShowRows();
}
