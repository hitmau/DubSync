using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;
using Microsoft.Win32;

namespace DubSync.Desktop.Views;

/// <summary>
/// Native Integration screen: game profile, plugin binding, runtime package,
/// in-game tests and runtime events. Uses the same /api/integration endpoints
/// as the web module.
/// </summary>
public partial class IntegrationView : UserControl
{
    private static readonly Brush Green = Hex("#24C78A");
    private static readonly Brush Amber = Hex("#E6B75A");
    private static readonly Brush Blue = Hex("#4EA1FF");
    private static readonly Brush Red = Hex("#F16B72");
    private static readonly Brush Muted = Hex("#8794A5");

    private readonly DubSyncApiClient _api;
    private readonly ProjectSummary _project;
    private JsonElement _profile;
    private JsonElement[] _plugins = [];
    private JsonElement[] _testRuns = [];
    private JsonElement _mapping;
    private bool _loaded;
    private bool _busy;
    private string _nextTab = "config";

    public IntegrationView(DubSyncApiClient api, ProjectSummary project)
    {
        _api = api;
        _project = project;
        InitializeComponent();
        WireReviewClearing();
        _api.SetProjectScope(project.ProjectId);
        GameTitle.Text = string.IsNullOrWhiteSpace(project.GameTitle) ? project.Name : project.GameTitle;
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        await LoadCoverAsync();
        await ReloadAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private async Task LoadCoverAsync()
    {
        try
        {
            var bytes = await _api.GetBytesAsync($"api/projects/{Uri.EscapeDataString(_project.ProjectId)}/cover");
            if (bytes.Length == 0) return;
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            CoverImage.Source = image;
        }
        catch { /* no cover: keep the placeholder */ }
    }

    private async Task ReloadAsync()
    {
        try
        {
            SetStatus("Carregando integração…", false);
            var profileTask = _api.GetJsonAsync("api/integration/profile");
            var pluginsTask = _api.GetJsonAsync("api/integration/plugins");
            var mappingTask = _api.GetJsonAsync("api/integration/mapping?limit=1&offset=0");
            var testsTask = _api.GetJsonAsync("api/integration/test-runs");
            var eventsTask = _api.GetJsonAsync("api/integration/runtime/events?limit=100");
            await Task.WhenAll(profileTask, pluginsTask, mappingTask, testsTask, eventsTask);
            _profile = Prop(profileTask.Result, "profile");
            _plugins = Array(pluginsTask.Result, "plugins");
            _mapping = mappingTask.Result;
            _testRuns = Array(testsTask.Result, "test_runs");
            FillHeader();
            FillProfileForm();
            if (!HasProfile && !_autoDetectTried)
            {
                _autoDetectTried = true;
                _ = Dispatcher.BeginInvoke(new Action(async () => await DetectProfileAsync(userRequested: false)));
            }
            FillOverview();
            FillPlugins();
            FillPublication();
            FillTests();
            FillEvents(Array(eventsTask.Result, "events"));
            FillSteps();
            SetStatus($"Atualizado às {DateTime.Now:HH:mm:ss}.", false);
        }
        catch (Exception exception) { SetStatus(exception.Message, true); }
    }

    // ---------- State helpers ----------

    private bool HasProfile => _profile.ValueKind == JsonValueKind.Object;
    private bool GameConfigured => HasProfile && Bool(_profile, "executable_exists") && !string.IsNullOrEmpty(Str(_profile, "game_build_id"));
    private bool HasBinding => HasProfile && Prop(_profile, "binding").ValueKind == JsonValueKind.Object;
    private JsonElement LatestPackage => HasProfile ? Prop(_profile, "latest_package") : default;
    private bool PackageReady => Str(LatestPackage, "status") == "ready";
    private string DeploymentStatus => Str(Prop(LatestPackage, "deployment"), "status");
    private bool CallbackObserved => HasProfile && Prop(_profile, "last_runtime_event").ValueKind == JsonValueKind.Object;
    private bool ResolvedObserved => HasProfile && Prop(_profile, "last_resolved_event").ValueKind == JsonValueKind.Object;
    private bool MatchedObserved => HasProfile && Prop(_profile, "last_matched_event").ValueKind == JsonValueKind.Object;
    private int Total => Int(_mapping, "total");
    private int Approved => Int(_mapping, "approved_count");
    private int Mapped => Int(_mapping, "mapped_count");
    private int AutoEligible => Int(_mapping, "auto_eligible_count");
    private int AutoAmbiguous => Int(_mapping, "auto_ambiguous_count");
    private int Eligible => _mapping.ValueKind == JsonValueKind.Object && _mapping.TryGetProperty("package_eligible_count", out var value)
        && value.TryGetInt32(out var number) ? number : Int(_mapping, "eligible_count");
    private bool GatePassed => _testRuns.Any(run => Bool(Prop(Prop(run, "summary_json"), "acceptance_gate"), "passed"));

    private IEnumerable<JsonElement> CompatiblePlugins => _plugins.Where(IsPluginCompatible);

    private bool IsPluginCompatible(JsonElement plugin)
    {
        var names = new[] { _project.GameTitle, _project.Name, _project.Slug }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.ToLowerInvariant()).ToArray();
        var games = Strings(plugin, "games_json");
        var gameMatch = games.Length == 0 || games.Any(game =>
        {
            var key = game.ToLowerInvariant();
            return key == "any" || names.Any(name => name.Contains(key) || key.Contains(name));
        });
        var engine = HasProfile ? Str(_profile, "engine").ToLowerInvariant() : "";
        if (engine == "unknown") engine = "";
        var engines = Strings(plugin, "engines_json");
        var engineMatch = engines.Length == 0 || engines.Any(item =>
        {
            var key = item.ToLowerInvariant();
            return key == "any" || engine.Length == 0 || engine.Contains(key) || key.Contains(engine);
        });
        // The generic visual fallback is only planned; do not present it as a working adapter.
        return gameMatch && engineMatch && Str(plugin, "status") != "planned";
    }

    // ---------- Header & steps ----------

    private void FillHeader()
    {
        var build = Prop(_profile, "build");
        var platform = FirstNonEmpty(Str(build, "platform"), _project.Platform, "Plataforma pendente");
        var version = Str(build, "version");
        GameSubtitle.Text = $"{platform} · {(version.Length > 0 ? $"Build {version}" : "Build não configurada")}";
        HeroDot.Fill = GameConfigured ? Green : Amber;
        var runtime = MatchedObserved ? ("Áudio no jogo confirmado", Green)
            : ResolvedObserved ? ("Fala reconhecida no jogo", Blue)
            : Bool(_profile, "runtime_ready") ? ("Runtime conectado", Green)
            : CallbackObserved ? ("Jogo enviou eventos", Blue)
            : ("Runtime pendente", Amber);
        RuntimeText.Text = runtime.Item1;
        RuntimeDot.Fill = runtime.Item2;
    }

    private void FillSteps()
    {
        StepsGrid.Children.Clear();
        var dubbed = _project.Summary.DubbingPercent;
        var steps = new (string Title, string Detail, int State, string Tip)[]
        {
            ("Dublagem aprovada", $"{Approved:N0} de {Total:N0} falas", Approved == 0 ? 0 : Approved >= Total && Total > 0 ? 2 : 1,
                $"A integração leva para o jogo as falas com take aprovado na Dublagem. Hoje: {dubbed:0.#}% das falas."),
            ("Perfil do jogo", GameConfigured ? "Executável e build ok" : HasProfile ? "Executável ou build pendentes" : "Não configurado",
                GameConfigured ? 2 : HasProfile ? 1 : 0, "Caminho do executável, pasta e build do jogo, na aba Configuração."),
            ("Plugin", HasBinding ? Str(Prop(_profile, "plugin"), "name") : CompatiblePlugins.Any() ? "Disponível, não vinculado" : "Sem plugin para este jogo",
                HasBinding ? 2 : 0, "O adaptador que toca as falas dubladas dentro do jogo."),
            ("Pacote no jogo", PackageReady ? DeploymentLabel(DeploymentStatus) : "Não gerado",
                PackageReady && DeploymentStatus == "deployed" ? 2 : PackageReady ? 1 : 0, "Pacote com os takes aprovados, gerado e ativado na pasta do jogo."),
            ("Prova no jogo", GatePassed ? "10 falas confirmadas" : MatchedObserved ? "Áudio tocou no jogo" : "Aguardando teste",
                GatePassed ? 2 : MatchedObserved ? 1 : 0, "Teste real: pelo menos 10 falas tocadas certas durante o jogo.")
        };
        for (var index = 0; index < steps.Length; index++)
        {
            var (title, detail, state, tip) = steps[index];
            var color = state == 2 ? Green : state == 1 ? Amber : Muted;
            var panel = new DockPanel { Margin = new Thickness(index == 0 ? 0 : 8, 0, 0, 0), ToolTip = tip, Background = Brushes.Transparent };
            var circle = new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13), BorderThickness = new Thickness(1.5),
                BorderBrush = color, Background = state == 2 ? Hex("#143A2C") : Brushes.Transparent, Margin = new Thickness(0, 0, 9, 0),
                Child = new TextBlock
                {
                    Text = state == 2 ? "✓" : (index + 1).ToString(CultureInfo.InvariantCulture), Foreground = color,
                    FontWeight = FontWeights.Bold, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            DockPanel.SetDock(circle, Dock.Left);
            panel.Children.Add(circle);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 12.5 });
            text.Children.Add(new TextBlock { Text = detail, FontSize = 11, Foreground = color == Muted ? (Brush)FindResource("MutedBrush") : color, TextTrimming = TextTrimming.CharacterEllipsis });
            panel.Children.Add(text);
            StepsGrid.Children.Add(panel);
        }
    }

    // ---------- Overview ----------

    private void FillOverview()
    {
        SummaryExecutable.Text = FirstNonEmpty(Str(_profile, "executable_path"), "Não configurado");
        SummaryEngine.Text = FirstNonEmpty(Str(_profile, "engine"), "—");
        SummaryPlugin.Text = FirstNonEmpty(Str(Prop(_profile, "plugin"), "name"), "Nenhum");
        SummaryMapping.Text = $"{AutoEligible:N0} por texto · {Mapped:N0} por gatilho";
        SummaryTakes.Text = $"{Approved:N0} de {Total:N0}";

        StatusList.Children.Clear();
        AddStatusRow(StatusList, GameConfigured, "Jogo configurado",
            GameConfigured ? "Executável encontrado · build cadastrada" : HasProfile ? "Executável não encontrado ou build pendente" : "Preencha a aba Configuração");
        AddStatusRow(StatusList, CallbackObserved, "Sinal do jogo",
            MatchedObserved ? "Áudio dublado tocou dentro do jogo" : ResolvedObserved ? "Fala reconhecida; confira se o áudio tocou"
            : CallbackObserved ? "Evento recebido; procurando o take aprovado" : "Aguardando a primeira fala real no jogo");
        AddStatusRow(StatusList, Eligible > 0, "Falas prontas para o jogo",
            Eligible > 0 ? $"{Eligible:N0} falas com take aprovado · {AutoAmbiguous:N0} com texto repetido serão ignoradas"
            : "Nenhuma fala com take aprovado ainda. Aprove takes na Dublagem.");

        var plugin = Prop(_profile, "plugin");
        var triggers = Strings(Prop(plugin, "manifest_json"), "trigger_types");
        var triggerTypes = triggers.Length > 0 ? triggers : CurrentTriggerTypes();
        CompatTrigger.Text = triggerTypes.Length == 0 ? "—" : string.Join(" · ", triggerTypes.Select(TriggerLabel));
        var audio = Prop(_profile, "audio_profile_json");
        var format = FirstNonEmpty(Str(audio, "format"), "ogg");
        var rate = Int(audio, "sample_rate");
        CompatAudio.Text = $"{format.ToUpperInvariant()}{(format == "wav" ? "" : " Vorbis")} · mono · {(rate > 0 ? rate : 24000) / 1000.0:0.#} kHz";
        CompatNote.Text = HasBinding
            ? Str(plugin, "description")
            : "O plugin recebe do jogo o início de cada fala e toca o take aprovado correspondente. Sem plugin, as falas ficam prontas mas não chegam ao jogo.";

        var hasCompatible = CompatiblePlugins.Any();
        NoPluginBanner.Visibility = HasBinding || hasCompatible ? Visibility.Collapsed : Visibility.Visible;
        if (CurrentTriggerTypes().Contains("sr2_voice_clip"))
            NoPluginText.Text = "Este projeto já sabe qual arquivo de voz do jogo corresponde a cada fala (TRACKS/EN/*.OGG). " +
                                "O caminho mais simples é um adaptador que gere os OGG dublados com o mesmo nome, numa pasta separada, sem apagar os originais. " +
                                "Esse adaptador ainda não existe; configure o perfil agora e aprove os takes na Dublagem.";

        (string Title, string Text, string Tab, string Button) next =
            _project.Summary.DubbingPercent < 100 && Approved < Total
                ? ("Dublar e aprovar as falas", $"Só falas com take aprovado vão para o jogo. Hoje são {Approved:N0} de {Total:N0}. Você pode configurar o jogo em paralelo.", "config", "Configurar o jogo  ›")
            : !GameConfigured ? ("Configurar o jogo", "Informe o executável, a pasta e a build do jogo.", "config", "Abrir configuração  ›")
            : !HasBinding ? (hasCompatible ? ("Vincular o plugin", "Escolha o adaptador que vai tocar as falas no jogo.", "plugins", "Abrir plugins  ›")
                                           : ("Criar um adaptador para este jogo", "Ainda não há plugin compatível com este jogo.", "plugins", "Ver plugins  ›"))
            : !PackageReady || DeploymentStatus != "deployed" ? ("Sincronizar o pacote", "Gere o pacote com os takes aprovados e ative-o na pasta do jogo.", "publication", "Abrir publicação  ›")
            : !GatePassed ? ("Validar 10 dublagens no jogo", "Abra o checklist e jogue: cada fala tocada certa conta para o aceite.", "tests", "Abrir testes  ›")
            : ("Integração validada", "O jogo já tocou as falas dubladas. Sincronize de novo sempre que aprovar novos takes.", "publication", "Abrir publicação  ›");
        NextStepTitle.Text = next.Title;
        NextStepText.Text = next.Text;
        NextStepButton.Content = next.Button;
        _nextTab = next.Tab;
    }

    private string[] CurrentTriggerTypes()
    {
        var items = Array(_mapping, "items");
        return items.Select(item => Str(item, "runtime_trigger_type")).Where(value => value.Length > 0).Distinct().ToArray();
    }

    private static string TriggerLabel(string type) => type switch
    {
        "articy_external_id" => "Articy ExternalId",
        "articy_object_id" => "Articy Object ID",
        "custom_event_id" => "ID customizado",
        "sr2_voice_clip" => "Arquivo de voz do jogo (TRACKS/*.OGG)",
        _ => type
    };

    private void AddStatusRow(Panel target, bool good, string title, string detail)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var icon = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = good ? Hex("#143A2C") : Hex("#2A2114"),
            Child = new TextBlock { Text = good ? "✓" : "·", Foreground = good ? Green : Amber, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 12.5 });
        text.Children.Add(new TextBlock { Text = detail, FontSize = 11, Foreground = (Brush)FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        row.Children.Add(text);
        target.Children.Add(row);
    }

    private void NextStep_Click(object sender, RoutedEventArgs e) => SelectTab(_nextTab);

    // ---------- Tabs ----------

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tab } || PageOverview is null) return;
        PageOverview.Visibility = tab == "overview" ? Visibility.Visible : Visibility.Collapsed;
        PageConfig.Visibility = tab == "config" ? Visibility.Visible : Visibility.Collapsed;
        PagePlugins.Visibility = tab == "plugins" ? Visibility.Visible : Visibility.Collapsed;
        PagePublication.Visibility = tab == "publication" ? Visibility.Visible : Visibility.Collapsed;
        PageTests.Visibility = tab == "tests" ? Visibility.Visible : Visibility.Collapsed;
        PageEvents.Visibility = tab == "events" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectTab(string tab)
    {
        foreach (var radio in ((Panel)TabOverview.Parent).Children.OfType<RadioButton>())
            if (Equals(radio.Tag, tab)) radio.IsChecked = true;
    }

    // ---------- Configuration ----------

    private void FillProfileForm()
    {
        var build = Prop(_profile, "build");
        var audio = Prop(_profile, "audio_profile_json");
        EngineInput.Text = FirstNonEmpty(Str(_profile, "engine") is var engine && engine != "unknown" ? engine : "", "");
        BuildInput.Text = FirstNonEmpty(Str(build, "version"), _project.GameVersion, "");
        PlatformInput.Text = FirstNonEmpty(Str(build, "platform"), _project.Platform, "");
        LanguageInput.Text = FirstNonEmpty(Str(_profile, "language"), _project.DubLanguage, "pt-BR");
        ExecutableInput.Text = Str(_profile, "executable_path");
        InstallRootInput.Text = Str(_profile, "install_root");
        var format = FirstNonEmpty(Str(audio, "format"), "ogg");
        FormatInput.SelectedItem = FormatInput.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, format)) ?? FormatInput.Items[0];
        var bitrate = Int(audio, "bitrate_kbps");
        BitrateInput.Text = (bitrate > 0 ? bitrate : 64).ToString(CultureInfo.InvariantCulture);
        var volume = audio.ValueKind == JsonValueKind.Object && audio.TryGetProperty("volume_percent", out var value) && value.TryGetDouble(out var number) ? number : 100;
        VolumeSlider.Value = volume <= 0 ? VolumeSlider.Minimum : Math.Clamp(Math.Round(20 * Math.Log10(volume / 100)), VolumeSlider.Minimum + 1, VolumeSlider.Maximum);
        UpdateVolumeLabel();
    }

    // ---------- Automatic detection ----------

    private static readonly Brush ReviewBorder = Hex("#E6B75A");
    private static readonly Brush ReviewBackground = Hex("#2E2715");
    private readonly Dictionary<Control, (Brush? Border, Brush? Background, object? Tip)> _highlighted = new();
    private bool _autoDetectTried;
    private bool _filling;

    private async void DetectProfile_Click(object sender, RoutedEventArgs e) => await DetectProfileAsync(userRequested: true);

    private async Task DetectProfileAsync(bool userRequested)
    {
        if (_busy) return;
        _busy = true;
        DetectButton.IsEnabled = false;
        DetectButton.Content = "Detectando…";
        try
        {
            var route = "api/integration/profile/detect";
            var result = await _api.GetJsonAsync(route);
            var fields = Prop(result, "fields");
            var confidence = Prop(result, "confidence");
            ClearHighlights();
            _filling = true;
            void Apply(Control control, string key, Action<string> setter)
            {
                var value = Str(fields, key);
                var level = Str(confidence, key);
                if (!string.IsNullOrEmpty(value)) setter(value);
                if (level is "review" or "missing") Highlight(control, level == "missing"
                    ? "Não encontrei este valor automaticamente. Preencha ou use o botão ao lado."
                    : "Valor sugerido automaticamente. Confira antes de salvar.");
            }
            Apply(InstallRootInput, "install_root", value => InstallRootInput.Text = value);
            Apply(ExecutableInput, "executable_path", value => ExecutableInput.Text = value);
            Apply(EngineInput, "engine", value => EngineInput.Text = value);
            Apply(PlatformInput, "platform", value => PlatformInput.Text = value);
            Apply(BuildInput, "build_version", value => BuildInput.Text = value);
            Apply(LanguageInput, "language", value => LanguageInput.Text = value);
            var format = Str(fields, "audio_format");
            if (!string.IsNullOrEmpty(format))
                FormatInput.SelectedItem = FormatInput.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, format)) ?? FormatInput.SelectedItem;
            _filling = false;

            var notes = Prop(result, "notes").ValueKind == JsonValueKind.Array
                ? Prop(result, "notes").EnumerateArray().Select(item => item.GetString() ?? "").Where(text => text.Length > 0).ToArray()
                : System.Array.Empty<string>();
            var found = Bool(result, "found");
            DetectBanner.Visibility = Visibility.Visible;
            DetectTitle.Text = !found
                ? "Não encontrei o jogo automaticamente."
                : _highlighted.Count == 0
                    ? "Tudo detectado. Confira e clique em Salvar configuração."
                    : $"Detectado. {_highlighted.Count} campo(s) em amarelo precisam da sua revisão.";
            DetectTitle.Foreground = found && _highlighted.Count == 0 ? Green : Amber;
            DetectBanner.BorderBrush = found && _highlighted.Count == 0 ? Hex("#24614A") : Hex("#6B5525");
            DetectBanner.Background = found && _highlighted.Count == 0 ? Hex("#13271F") : Hex("#2A2414");
            DetectNotes.Text = string.Join(Environment.NewLine, notes);
            ProfileMessage.Text = "Os valores detectados ainda não foram salvos.";
            ProfileMessage.Foreground = Amber;
        }
        catch (Exception exception)
        {
            if (userRequested)
            {
                ProfileMessage.Text = $"Não foi possível detectar: {exception.Message}";
                ProfileMessage.Foreground = Red;
            }
        }
        finally
        {
            _filling = false;
            _busy = false;
            DetectButton.IsEnabled = true;
            DetectButton.Content = "✨  Detectar automaticamente";
        }
    }

    private void Highlight(Control control, string tip)
    {
        if (!_highlighted.ContainsKey(control))
            _highlighted[control] = (control.BorderBrush, control.Background, control.ToolTip);
        control.BorderBrush = ReviewBorder;
        control.Background = ReviewBackground;
        control.BorderThickness = new Thickness(1.5);
        control.ToolTip = tip;
    }

    private void ClearHighlight(Control control)
    {
        if (!_highlighted.Remove(control, out var original)) return;
        control.ClearValue(Control.BorderBrushProperty);
        control.ClearValue(Control.BackgroundProperty);
        control.ClearValue(Control.BorderThicknessProperty);
        control.ToolTip = original.Tip;
    }

    private void ClearHighlights()
    {
        foreach (var control in _highlighted.Keys.ToArray()) ClearHighlight(control);
    }

    private void WireReviewClearing()
    {
        foreach (var box in new[] { InstallRootInput, ExecutableInput, BuildInput })
            box.TextChanged += (_, _) => { if (!_filling) ClearHighlight(box); };
        foreach (var combo in new[] { EngineInput, PlatformInput, LanguageInput })
        {
            combo.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
                new TextChangedEventHandler((_, _) => { if (!_filling) ClearHighlight(combo); }));
            combo.SelectionChanged += (_, _) => { if (!_filling) ClearHighlight(combo); };
        }
    }

    private double VolumePercent => VolumeSlider.Value <= VolumeSlider.Minimum ? 0 : Math.Round(100 * Math.Pow(10, VolumeSlider.Value / 20), 4);

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateVolumeLabel();

    private void UpdateVolumeLabel()
    {
        if (VolumeLabel is null) return;
        VolumeLabel.Text = VolumePercent == 0 ? "Mudo" : $"{VolumePercent:0}% · {(VolumeSlider.Value > 0 ? "+" : "")}{VolumeSlider.Value:0} dB";
    }

    private void PickExecutable_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Localizar executável do jogo", Filter = "Executáveis (*.exe)|*.exe|Todos os arquivos|*.*" };
        var current = ExecutableInput.Text.Trim();
        if (File.Exists(current)) dialog.InitialDirectory = Path.GetDirectoryName(current);
        else if (Directory.Exists(InstallRootInput.Text.Trim())) dialog.InitialDirectory = InstallRootInput.Text.Trim();
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        ExecutableInput.Text = dialog.FileName;
        if (string.IsNullOrWhiteSpace(InstallRootInput.Text)) InstallRootInput.Text = Path.GetDirectoryName(dialog.FileName) ?? "";
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Localizar pasta do jogo" };
        if (Directory.Exists(InstallRootInput.Text.Trim())) dialog.InitialDirectory = InstallRootInput.Text.Trim();
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) InstallRootInput.Text = dialog.FolderName;
    }

    private async void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!int.TryParse(BitrateInput.Text.Trim(), out var bitrate) || bitrate is < 32 or > 192)
        {
            ProfileMessage.Text = "A taxa OGG precisa ficar entre 32 e 192 kbps.";
            ProfileMessage.Foreground = Amber;
            return;
        }
        var language = LanguageInput.Text.Trim();
        if (language.Length < 2)
        {
            ProfileMessage.Text = "Informe o idioma do runtime (ex.: pt-BR).";
            ProfileMessage.Foreground = Amber;
            return;
        }
        _busy = true;
        ProfileMessage.Text = "Salvando…";
        ProfileMessage.Foreground = (Brush)FindResource("MutedBrush");
        try
        {
            var result = await _api.PutAsync("api/integration/profile", new
            {
                language,
                engine = FirstNonEmpty(EngineInput.Text.Trim(), "unknown"),
                build_version = BuildInput.Text.Trim(),
                platform = PlatformInput.Text.Trim(),
                executable_path = ExecutableInput.Text.Trim(),
                install_root = InstallRootInput.Text.Trim(),
                audio_format = (FormatInput.SelectedItem as ComboBoxItem)?.Tag as string ?? "ogg",
                bitrate_kbps = bitrate,
                volume_percent = VolumePercent
            });
            var exists = Bool(Prop(result, "profile"), "executable_exists");
            ProfileMessage.Text = exists ? "Configuração salva." : "Configuração salva, mas o executável não foi encontrado nesse caminho.";
            ProfileMessage.Foreground = exists ? Green : Amber;
            ClearHighlights();
            DetectBanner.Visibility = Visibility.Collapsed;
            await ReloadAsync();
        }
        catch (Exception exception)
        {
            ProfileMessage.Text = exception.Message;
            ProfileMessage.Foreground = Red;
        }
        finally { _busy = false; }
    }

    // ---------- Plugins ----------

    private void ShowAllPlugins_Click(object sender, RoutedEventArgs e) => FillPlugins();

    private void FillPlugins()
    {
        PluginList.Children.Clear();
        var activeId = Str(Prop(_profile, "plugin"), "plugin_record_id");
        var list = ShowAllPlugins.IsChecked == true ? _plugins
            : _plugins.Where(plugin => IsPluginCompatible(plugin) || Str(plugin, "plugin_record_id") == activeId).ToArray();
        if (list.Length == 0)
        {
            PluginList.Children.Add(new TextBlock
            {
                Text = "Nenhum plugin compatível com este jogo. Marque \"Mostrar todos\" para ver o catálogo completo.",
                Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(4, 8, 0, 0), TextWrapping = TextWrapping.Wrap
            });
            return;
        }
        foreach (var plugin in list)
        {
            var id = Str(plugin, "plugin_record_id");
            var active = id == activeId;
            var compatible = IsPluginCompatible(plugin);
            var installed = active && Bool(_profile, "runtime_installed");
            var status = installed ? ("Instalado no jogo", Green)
                : active && MatchedObserved ? ("Funcionando no jogo", Green)
                : Str(plugin, "status") switch
                {
                    "installed" => ("Instalado", Green),
                    "adapter_pending" => ("Adaptador em validação", Amber),
                    "metadata_only" => ("Manifesto · não verificado", Amber),
                    _ => ("Planejado", Muted)
                };
            var card = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"), BorderBrush = active ? Blue : (Brush)FindResource("BorderBrushSoft"),
                BorderThickness = new Thickness(active ? 1.5 : 1), CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(0, 0, 0, 10)
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(new Border
            {
                Width = 42, Height = 42, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top,
                Background = Hex("#2B2150"), Child = new TextBlock { Text = "✣", FontSize = 18, Foreground = Hex("#B9A6FF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
            var copy = new StackPanel();
            Grid.SetColumn(copy, 1);
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock { Text = Str(plugin, "name"), FontSize = 15, FontWeight = FontWeights.SemiBold });
            titleRow.Children.Add(new TextBlock { Text = $"v{Str(plugin, "version")}", FontSize = 11, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(8, 3, 0, 0) });
            copy.Children.Add(titleRow);
            copy.Children.Add(new TextBlock { Text = Str(plugin, "description"), FontSize = 11.5, Foreground = (Brush)FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) });
            var tags = new WrapPanel();
            foreach (var tag in Strings(plugin, "engines_json").Concat(Strings(plugin, "capabilities_json").Take(5).Select(value => value.Replace('_', ' '))))
                tags.Children.Add(new Border
                {
                    Background = Hex("#13243A"), CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(0, 0, 6, 4),
                    Child = new TextBlock { Text = tag, FontSize = 10.5, Foreground = Hex("#A9C3D4") }
                });
            copy.Children.Add(tags);
            grid.Children.Add(copy);
            var actions = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MinWidth = 160 };
            Grid.SetColumn(actions, 2);
            actions.Children.Add(new TextBlock { Text = "● " + status.Item1, Foreground = status.Item2, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 8) });
            var button = new Button { Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Right };
            if (active)
            {
                button.Content = "Remover vínculo";
                button.ToolTip = "Desvincula o plugin deste jogo. O pacote atual fica desatualizado.";
                button.Click += async (_, _) => await UnbindAsync();
            }
            else
            {
                button.Content = "Vincular ao jogo";
                button.Style = (Style)FindResource("PrimaryButton");
                button.IsEnabled = HasProfile && compatible;
                button.ToolTip = !HasProfile ? "Salve a configuração do jogo primeiro."
                    : !compatible ? "Este plugin não declara compatibilidade com este jogo ou engine."
                    : "Vincular este adaptador ao jogo atual.";
                ToolTipService.SetShowOnDisabled(button, true);
                button.Click += async (_, _) => await BindAsync(id);
            }
            actions.Children.Add(button);
            grid.Children.Add(actions);
            card.Child = grid;
            PluginList.Children.Add(card);
        }
    }

    private async Task BindAsync(string pluginRecordId)
    {
        try
        {
            await _api.PostAsync("api/integration/bindings", new { plugin_record_id = pluginRecordId });
            SetStatus("Plugin vinculado ao jogo.", false);
            await ReloadAsync();
        }
        catch (Exception exception) { SetStatus(exception.Message, true); }
    }

    private async Task UnbindAsync()
    {
        if (MessageBox.Show(Window.GetWindow(this), "Remover o vínculo do plugin com este jogo?\n\nO pacote atual fica desatualizado até um novo vínculo.",
                "Remover vínculo", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            await _api.DeleteJsonAsync("api/integration/bindings");
            SetStatus("Vínculo removido.", false);
            await ReloadAsync();
        }
        catch (Exception exception) { SetStatus(exception.Message, true); }
    }

    // ---------- Publication ----------

    private void FillPublication()
    {
        var audio = Prop(_profile, "audio_profile_json");
        var format = FirstNonEmpty(Str(audio, "format"), "ogg");
        PubFormat.Text = format == "wav" ? "WAV" : $"OGG Vorbis · {Math.Max(Int(audio, "bitrate_kbps"), 32)} kbps";
        PubEligible.Text = $"{Eligible:N0}";
        PubAdapter.Text = FirstNonEmpty(Str(Prop(_profile, "plugin"), "name"), "Pendente");
        BuildPackageButton.IsEnabled = HasBinding && Eligible > 0;
        BuildPackageButton.ToolTip = !HasBinding ? "Vincule um plugin antes de gerar o pacote."
            : Eligible == 0 ? "Nenhuma fala com take aprovado ainda." : "Gerar o pacote e ativá-lo na pasta do jogo.";
        ToolTipService.SetShowOnDisabled(BuildPackageButton, true);
        if (string.IsNullOrWhiteSpace(PackageMessage.Text))
            PackageMessage.Text = !HasBinding ? "Vincule um plugin para liberar a sincronização." : Eligible == 0 ? "Aprove takes na Dublagem para gerar o pacote." : "";
        ShowPackage(LatestPackage);
    }

    private string? _packageId;

    private void ShowPackage(JsonElement package)
    {
        if (package.ValueKind != JsonValueKind.Object)
        {
            PackageBox.Visibility = Visibility.Collapsed;
            _packageId = null;
            return;
        }
        _packageId = Str(package, "package_id");
        var ready = Str(package, "status") is "ready" or "";
        PackageBox.Visibility = Visibility.Visible;
        PackageTitle.Text = $"Pacote {FirstNonEmpty(Str(package, "package_version"), Str(package, "version"))}{(ready ? "" : " · desatualizado")}";
        var count = Int(package, "mapped_count") > 0 ? Int(package, "mapped_count") : Int(package, "entry_count");
        var created = DateTime.TryParse(Str(package, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.ToLocalTime().ToString("dd/MM/yyyy HH:mm") : "";
        PackageDetail.Text = $"{count:N0} falas · {DeploymentLabel(Str(Prop(package, "deployment"), "status"))}{(created.Length > 0 ? $" · gerado em {created}" : "")}";
        DownloadButton.IsEnabled = ready;
    }

    private static string DeploymentLabel(string status) => status switch
    {
        "deployed" => "ativo no jogo",
        "plugin_not_installed" => "plugin não instalado no jogo",
        "game_folder_not_configured" => "pasta do jogo não configurada",
        "deployment_failed" => "falha ao copiar para o jogo",
        "not_active" => "copiado, mas não ativo",
        "not_deployed" => "gerado, ainda não copiado para o jogo",
        "" => "gerado",
        _ => status
    };

    private async void BuildPackage_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        BuildPackageButton.IsEnabled = false;
        PackageMessage.Text = "Gerando pacote…";
        PackageMessage.Foreground = (Brush)FindResource("MutedBrush");
        try
        {
            var result = await _api.PostLongAsync("api/integration/packages", new { version = FirstNonEmpty(PackageVersion.Text.Trim(), "0.1.0") });
            var deployed = Str(Prop(result, "deployment"), "status") == "deployed";
            PackageMessage.Text = deployed ? "Pacote gerado, copiado e ativado no jogo." : "Pacote gerado; a ativação no jogo ainda está pendente.";
            PackageMessage.Foreground = deployed ? Green : Amber;
            await ReloadAsync();
        }
        catch (Exception exception)
        {
            PackageMessage.Text = exception.Message;
            PackageMessage.Foreground = Red;
        }
        finally
        {
            _busy = false;
            BuildPackageButton.IsEnabled = HasBinding && Eligible > 0;
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_packageId)) return;
        var dialog = new SaveFileDialog { Title = "Salvar pacote runtime", Filter = "Pacote ZIP (*.zip)|*.zip", FileName = $"{_project.Slug}-{_packageId}.zip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var bytes = await _api.GetBytesAsync($"api/integration/packages/{Uri.EscapeDataString(_packageId)}/download");
            await File.WriteAllBytesAsync(dialog.FileName, bytes);
            SetStatus($"Pacote salvo em {dialog.FileName}.", false);
        }
        catch (Exception exception) { SetStatus(exception.Message, true); }
    }

    // ---------- Tests ----------

    private void FillTests()
    {
        TestPrereqList.Children.Clear();
        AddStatusRow(TestPrereqList, HasBinding, "Plugin vinculado", HasBinding ? Str(Prop(_profile, "plugin"), "name") : "Escolha o adaptador na aba Plugins.");
        AddStatusRow(TestPrereqList, PackageReady, "Pacote gerado", PackageReady ? DeploymentLabel(DeploymentStatus) : "Gere o pacote na aba Publicação.");
        AddStatusRow(TestPrereqList, MatchedObserved, "Jogo e plugin conversando",
            MatchedObserved ? "O plugin encontrou e tocou um take aprovado dentro do jogo." : ResolvedObserved ? "O plugin encontrou o take; a reprodução ainda não foi confirmada." : "Aguardando o primeiro diálogo real no jogo.");
        StartTestButton.IsEnabled = PackageReady;
        StartTestButton.ToolTip = PackageReady ? "Abre um checklist com as falas do último pacote." : "Gere um pacote antes de abrir um checklist.";
        ToolTipService.SetShowOnDisabled(StartTestButton, true);

        TestRunList.Children.Clear();
        if (_testRuns.Length == 0)
        {
            TestRunList.Children.Add(new TextBlock { Text = "Nenhum teste registrado.", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(4, 0, 0, 0) });
            return;
        }
        foreach (var run in _testRuns)
        {
            var summary = Prop(run, "summary_json");
            var gate = Prop(summary, "acceptance_gate");
            var status = Str(run, "status");
            var passed = Bool(gate, "passed");
            var (label, color) = passed ? ("Aceite aprovado", Green) : status switch
            {
                "running" => ("Em andamento", Blue),
                "incomplete" => ("Incompleto", Amber),
                "failed" => ("Falhou", Red),
                _ => (status, Muted)
            };
            var card = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"), BorderBrush = (Brush)FindResource("BorderBrushSoft"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 0, 0, 8)
            };
            var dock = new DockPanel();
            if (status == "running")
            {
                var finish = new Button { Content = "Encerrar", Padding = new Thickness(10, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Fecha o checklist; o resultado usa só os eventos já registrados." };
                var id = Str(run, "test_run_id");
                finish.Click += async (_, _) => await FinishTestAsync(id);
                DockPanel.SetDock(finish, Dock.Right);
                dock.Children.Add(finish);
            }
            var text = new StackPanel();
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new TextBlock { Text = "● " + label, Foreground = color, FontWeight = FontWeights.SemiBold });
            var started = DateTime.TryParse(Str(run, "started_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.ToLocalTime().ToString("dd/MM/yyyy HH:mm") : "";
            head.Children.Add(new TextBlock { Text = $"  ·  {started}", Foreground = (Brush)FindResource("MutedBrush"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });
            text.Children.Add(head);
            var correct = Int(gate, "correct_starts");
            var required = Int(gate, "required_dialogues") > 0 ? Int(gate, "required_dialogues") : 10;
            text.Children.Add(new TextBlock
            {
                Text = $"{Int(run, "result_count")} de {Int(run, "expected_count")} falas com resultado · {correct} tocadas certas (aceite exige {required})",
                FontSize = 11.5, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 3, 0, 0)
            });
            dock.Children.Add(text);
            card.Child = dock;
            TestRunList.Children.Add(card);
        }
    }

    private async void StartTest_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_packageId)) return;
        try
        {
            var run = await _api.PostAsync("api/integration/test-runs", new { package_id = _packageId });
            SetStatus($"Checklist aberto com {Int(run, "expected_count")} falas. Agora jogue: os resultados chegam pelos eventos do jogo.", false);
            await ReloadAsync();
        }
        catch (Exception exception) { SetStatus(exception.Message, true); }
    }

    private async Task FinishTestAsync(string testRunId)
    {
        try
        {
            await _api.PostEmptyAsync($"api/integration/test-runs/{Uri.EscapeDataString(testRunId)}/finish");
            SetStatus("Checklist encerrado.", false);
            await ReloadAsync();
        }
        catch (Exception exception) { SetStatus(exception.Message, true); }
    }

    // ---------- Runtime events ----------

    private sealed record RuntimeEventRow(string When, string Type, string Trigger, string Result, Brush ResultColor);

    private void FillEvents(JsonElement[] events)
    {
        EventsGrid.ItemsSource = events.Select(item =>
        {
            var when = DateTime.TryParse(FirstNonEmpty(Str(item, "received_at"), Str(item, "occurred_at")), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var date) ? date.ToLocalTime().ToString("dd/MM HH:mm:ss") : "";
            var trigger = Prop(item, "trigger");
            var details = Prop(item, "details");
            var resolution = Str(item, "resolution");
            var reason = FirstNonEmpty(Str(details, "playback_error"), Str(details, "reason"));
            var played = Bool(details, "playback_started");
            var (result, color) = played ? ("Take tocado no jogo", Green)
                : resolution is "matched" or "resolved" ? ($"Fala reconhecida{(reason.Length > 0 ? $" · {reason}" : "")}", Blue)
                : resolution == "unmapped" ? ($"Fala não encontrada{(reason.Length > 0 ? $" · {reason}" : "")}", Amber)
                : (FirstNonEmpty(resolution, reason, "—"), Muted);
            var type = Str(item, "event_type") switch
            {
                "dialogue_start" => "Início de fala",
                "dialogue_end" => "Fim de fala",
                "bridge_connected" => "Plugin conectado",
                "bridge_disconnected" => "Plugin desconectado",
                "scene_changed" => "Troca de cena",
                var other => other
            };
            return new RuntimeEventRow(when, type, $"{Str(trigger, "type")} {Str(trigger, "id")}".Trim(), result, color);
        }).ToList();
    }

    // ---------- Utilities ----------

    private void SetStatus(string message, bool error)
    {
        StatusMessage.Text = message;
        StatusMessage.Foreground = error ? Red : (Brush)FindResource("MutedBrush");
    }

    private static Brush Hex(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }

    private static JsonElement Prop(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;

    private static string Str(JsonElement value, string name)
    {
        var item = Prop(value, name);
        return item.ValueKind switch
        {
            JsonValueKind.String => item.GetString() ?? "",
            JsonValueKind.Number => item.ToString(),
            _ => ""
        };
    }

    private static int Int(JsonElement value, string name) =>
        Prop(value, name) is { ValueKind: JsonValueKind.Number } item && item.TryGetInt32(out var number) ? number : 0;

    private static bool Bool(JsonElement value, string name) => Prop(value, name).ValueKind == JsonValueKind.True;

    private static JsonElement[] Array(JsonElement value, string name) =>
        Prop(value, name) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().ToArray() : [];

    private static string[] Strings(JsonElement value, string name) =>
        Array(value, name).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString() ?? "").ToArray();

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
}
