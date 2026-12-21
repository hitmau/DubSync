using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;
using Microsoft.Win32;

namespace DubSync.Desktop.Views;

public partial class RoiSettingsWindow : Window
{
    private readonly DubSyncApiClient _api;
    private readonly HashSet<string> _persistedCharacterIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _profilesAvailable;
    private bool _saving;

    public CaptureRoiRegion WorkingRegion { get; }
    public ObservableCollection<CaptureRoiCharacterProfile> CharacterProfiles { get; } = [];
    public bool MarkSpeakerRegionRequested { get; private set; }

    public RoiSettingsWindow(DubSyncApiClient api, CaptureRoiRegion region)
    {
        _api = api;
        WorkingRegion = region.Copy();
        InitializeComponent();
        DataContext = WorkingRegion;
        Characters.ItemsSource = CharacterProfiles;
        TitleText.Text = $"Configurar {WorkingRegion.Name}";
        Loaded += LoadProfilesAsync;
        SetTab("character");
    }

    private async void LoadProfilesAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            var profiles = await _api.GetRoiCharactersAsync(WorkingRegion.RoiId);
            CharacterProfiles.Clear();
            _persistedCharacterIds.Clear();
            foreach (var profile in profiles)
            {
                _persistedCharacterIds.Add(profile.CharacterId);
                profile.PhotoUrl = string.IsNullOrWhiteSpace(profile.PhotoUrl) ? null : profile.PhotoUrl;
                CharacterProfiles.Add(profile);
            }
            await Task.WhenAll(CharacterProfiles.Where(profile => !string.IsNullOrWhiteSpace(profile.PhotoName)).Select(async profile =>
            {
                try { profile.PhotoData = await _api.GetRoiCharacterPhotoAsync(profile.CharacterId); }
                catch { /* A foto indisponível usa a inicial e não bloqueia os dados do perfil. */ }
            }));
            await LoadVoiceAssignmentsAsync();
            _profilesAvailable = true;
            ProfileStatus.Text = CharacterProfiles.Count == 0
                ? "Nenhum personagem vinculado a esta região ainda."
                : $"{CharacterProfiles.Count} personagem(ns) vinculado(s) a esta região.";
        }
        catch (Exception exception)
        {
            _profilesAvailable = false;
            ProfileStatus.Text = "Não foi possível carregar os personagens agora. As demais opções da ROI podem ser editadas; os perfis atuais serão preservados.";
            ProfileStatus.ToolTip = exception.Message;
            ProfileStatus.Foreground = System.Windows.Media.Brushes.Orange;
        }
    }

    private async Task LoadVoiceAssignmentsAsync()
    {
        try
        {
            var overview = await _api.GetDubbingOverviewAsync();
            if (!overview.TryGetProperty("characters", out var characters) || characters.ValueKind != System.Text.Json.JsonValueKind.Array)
                throw new InvalidOperationException("A Dublagem não retornou a lista de personagens.");

            foreach (var profile in CharacterProfiles)
            {
                var dubbingCharacter = characters.EnumerateArray().FirstOrDefault(candidate =>
                    string.Equals(GetString(candidate, "legacy_character_profile_id"), profile.CharacterId, StringComparison.OrdinalIgnoreCase));
                profile.VoiceOptions.Clear();
                if (dubbingCharacter.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    profile.DubbingCharacterId = null;
                    profile.DubbingNameVerified = false;
                    profile.IdentityVerificationEnabled = false;
                    profile.SelectedVoiceProfileId = null;
                    profile.InitialVoiceProfileId = null;
                    profile.VoiceSelectionEnabled = false;
                    profile.VoiceMappingMessage = "Sincronize este personagem na Dublagem para associar uma voz.";
                    continue;
                }

                profile.DubbingCharacterId = GetString(dubbingCharacter, "character_id");
                var nameVerified = dubbingCharacter.TryGetProperty("name_verified", out var verified) && verified.ValueKind == System.Text.Json.JsonValueKind.True;
                profile.DubbingNameVerified = nameVerified;
                profile.IdentityVerificationEnabled = !nameVerified && !string.IsNullOrWhiteSpace(profile.DubbingCharacterId);
                var selectedVoiceId = GetString(dubbingCharacter, "default_voice_profile_id");
                profile.InitialVoiceProfileId = selectedVoiceId;
                profile.SelectedVoiceProfileId = selectedVoiceId;
                profile.VoiceOptions.Add(new CaptureRoiVoiceOption(null, "Sem perfil padrão"));

                var voiceCount = 0;
                if (dubbingCharacter.TryGetProperty("voice_profiles", out var voices) && voices.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var voice in voices.EnumerateArray())
                    {
                        if (!voice.TryGetProperty("active", out var active) || active.ValueKind != System.Text.Json.JsonValueKind.True) continue;
                        var voiceId = GetString(voice, "voice_profile_id");
                        if (string.IsNullOrWhiteSpace(voiceId)) continue;
                        var name = GetString(voice, "name") ?? "Perfil de voz";
                        var ready = voice.TryGetProperty("ready", out var readyValue) && readyValue.ValueKind == System.Text.Json.JsonValueKind.True;
                        profile.VoiceOptions.Add(new CaptureRoiVoiceOption(voiceId, ready ? name : $"{name} · incompleto"));
                        voiceCount++;
                    }
                }

                profile.VoiceSelectionEnabled = nameVerified && voiceCount > 0 && !string.IsNullOrWhiteSpace(profile.DubbingCharacterId);
                profile.VoiceMappingMessage = !nameVerified
                    ? "Confirme o nome deste personagem aqui ou na tela Dublagem para liberar a associação de voz."
                    : voiceCount == 0
                        ? "Cadastre um perfil vocal na tela Dublagem para escolher a voz."
                        : "O perfil escolhido será usado como voz padrão deste personagem na Dublagem.";
            }
        }
        catch (Exception exception)
        {
            foreach (var profile in CharacterProfiles)
            {
                profile.VoiceOptions.Clear();
                profile.SelectedVoiceProfileId = null;
                profile.InitialVoiceProfileId = null;
                profile.VoiceSelectionEnabled = false;
                profile.DubbingNameVerified = false;
                profile.IdentityVerificationEnabled = false;
                profile.VoiceMappingMessage = "Perfis de voz indisponíveis agora; nomes e configurações da área continuam editáveis.";
            }
            ProfileStatus.ToolTip = exception.Message;
        }
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tab }) SetTab(tab);
    }

    private void SetTab(string tab)
    {
        LifetimePage.Visibility = tab == "lifetime" ? Visibility.Visible : Visibility.Collapsed;
        CharacterPage.Visibility = tab == "character" ? Visibility.Visible : Visibility.Collapsed;
        MotionPage.Visibility = tab == "motion" ? Visibility.Visible : Visibility.Collapsed;
        LifetimeTab.Background = tab == "lifetime" ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(31, 83, 128)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(23, 40, 61));
        CharacterTab.Background = tab == "character" ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(31, 83, 128)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(23, 40, 61));
        MotionTab.Background = tab == "motion" ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(31, 83, 128)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(23, 40, 61));
    }

    private void AddLifetime_Click(object sender, RoutedEventArgs e) =>
        WorkingRegion.LifetimeWindows.Add(new CaptureRoiLifetimeWindow { Start = 0, End = 60 });

    private void RemoveLifetime_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CaptureRoiLifetimeWindow row })
            WorkingRegion.LifetimeWindows.Remove(row);
    }

    private void AddMotion_Click(object sender, RoutedEventArgs e) =>
        WorkingRegion.MotionKeyframes.Add(new CaptureRoiMotionKeyframe
        {
            Time = WorkingRegion.MotionKeyframes.Count == 0 ? 0 : WorkingRegion.MotionKeyframes[^1].Time + 1,
            X = WorkingRegion.X, Y = WorkingRegion.Y, Width = WorkingRegion.Width, Height = WorkingRegion.Height
        });

    private void RemoveMotion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CaptureRoiMotionKeyframe row })
            WorkingRegion.MotionKeyframes.Remove(row);
    }

    private void AddColorRule_Click(object sender, RoutedEventArgs e) =>
        WorkingRegion.ColorRules.Add(new CaptureRoiColorRule { Name = "", Color = "#FFFFFF", Tolerance = 100 });

    private void RemoveColorRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CaptureRoiColorRule row })
            WorkingRegion.ColorRules.Remove(row);
    }

    private void AddCharacter_Click(object sender, RoutedEventArgs e) =>
        CharacterProfiles.Add(new CaptureRoiCharacterProfile { Name = "", Color = "#4B8EE8" });

    private async void RemoveCharacter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiCharacterProfile profile }) return;
        if (_persistedCharacterIds.Contains(profile.CharacterId))
        {
            try
            {
                var usage = await _api.GetRoiCharacterUsageAsync(profile.CharacterId);
                var linkedCaptions = usage.TryGetProperty("linked_captions", out var captionCount)
                    && captionCount.TryGetInt32(out var count) ? count : 0;
                if (linkedCaptions > 0)
                {
                    var locations = new List<string>();
                    if (usage.TryGetProperty("videos", out var videos) && videos.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var video in videos.EnumerateArray())
                        {
                            var title = GetString(video, "title") ?? "Vídeo sem identificação";
                            if (!video.TryGetProperty("blocks", out var blocks)
                                || blocks.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
                            foreach (var block in blocks.EnumerateArray())
                            {
                                var blockIndex = block.TryGetProperty("block_index", out var index)
                                    && index.TryGetInt32(out var value) ? value : 0;
                                var blockCaptions = block.TryGetProperty("linked_captions", out var amount)
                                    && amount.TryGetInt32(out var linked) ? linked : 0;
                                locations.Add($"• {title} — Bloco {blockIndex}: {blockCaptions:N0} legenda(s)");
                            }
                        }
                    }
                    var locationText = locations.Count > 0
                        ? string.Join(Environment.NewLine, locations)
                        : $"{linkedCaptions:N0} legenda(s) vinculada(s), sem identificação do vídeo/bloco.";
                    MessageBox.Show(this,
                        $"Não é possível excluir {profile.Name}: existem {linkedCaptions:N0} legenda(s) vinculadas.\n\n" +
                        $"{locationText}\n\nRemova ou reatribua essas legendas antes de excluir o personagem.",
                        "Personagem em uso", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            catch (Exception exception)
            {
                ErrorText.Text = $"Não foi possível verificar as legendas vinculadas. O personagem foi mantido. {exception.Message}";
                return;
            }
        }
        CharacterProfiles.Remove(profile);
        ErrorText.Text = "";
    }

    private async void AttachPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiCharacterProfile profile }) return;
        var picker = new OpenFileDialog
        {
            Title = "Escolha a foto do personagem",
            Filter = "Imagens compatíveis|*.jpg;*.jpeg;*.png;*.webp|Todos os arquivos|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        var info = new FileInfo(picker.FileName);
        if (info.Length > 10 * 1024 * 1024) { ErrorText.Text = "A foto pode ter no máximo 10 MiB."; return; }
        profile.PhotoPath = picker.FileName;
        profile.PhotoName = Path.GetFileName(picker.FileName);
        profile.PhotoData = await File.ReadAllBytesAsync(picker.FileName);
    }

    private void AttachAudio_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiCharacterProfile profile }) return;
        var picker = new OpenFileDialog
        {
            Title = "Escolha a referência de voz do personagem",
            Filter = "Áudio MP3 ou WAV|*.mp3;*.wav|Todos os arquivos|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        profile.AudioPath = picker.FileName;
        profile.SampleMp3Name = Path.GetFileName(picker.FileName);
    }

    private async void VerifyCharacterIdentity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiCharacterProfile profile }) return;
        if (string.IsNullOrWhiteSpace(profile.DubbingCharacterId))
        {
            ErrorText.Text = "Salve o personagem na ROI e abra esta configuração novamente antes de confirmar o nome.";
            return;
        }
        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            ErrorText.Text = "Informe o nome do personagem antes de confirmar a identidade.";
            return;
        }
        if (MessageBox.Show(
                $"Confirma que ‘{profile.Name}’ é o nome correto deste personagem? Essa confirmação libera a escolha do perfil de voz.",
                "Confirmar identidade do personagem", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        profile.IdentityVerificationEnabled = false;
        profile.VoiceMappingMessage = "Confirmando a identidade…";
        ErrorText.Text = "";
        try
        {
            await _api.VerifyDubbingCharacterIdentityAsync(profile.DubbingCharacterId, profile.Name, profile.Alias, profile.Notes);
            profile.DubbingNameVerified = true;
            await LoadVoiceAssignmentsAsync();
            ErrorText.Text = "Nome confirmado. Agora escolha o perfil vocal na lista.";
        }
        catch (Exception exception)
        {
            profile.IdentityVerificationEnabled = true;
            profile.VoiceMappingMessage = "Não foi possível confirmar o nome. Tente novamente.";
            ErrorText.Text = exception.Message;
        }
    }

    private void MarkSpeakerRegion_Click(object sender, RoutedEventArgs e)
    {
        WorkingRegion.SpeakerEnabled = true;
        MarkSpeakerRegionRequested = true;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        _saving = true;
        ErrorText.Text = "";
        try
        {
            if (string.IsNullOrWhiteSpace(WorkingRegion.Name))
                throw new InvalidOperationException("Informe um nome para a região.");
            WorkingRegion.PrefixBeforeColon = WorkingRegion.CharacterDetectionEnabled;
            if (WorkingRegion.LifetimeEnabled && WorkingRegion.LifetimeWindows.Count == 0)
                throw new InvalidOperationException("Adicione pelo menos um período de vida para esta ROI.");
            if (WorkingRegion.LifetimeWindows.Any(row => row.Start < 0 || row.End <= row.Start))
                throw new InvalidOperationException("O fim de cada período precisa ser maior que o início.");
            if (WorkingRegion.MotionEnabled && WorkingRegion.MotionKeyframes.Count == 0)
                throw new InvalidOperationException("Adicione pelo menos uma posição para a ROI em movimento.");
            if (WorkingRegion.ColorRules.Any(rule => string.IsNullOrWhiteSpace(rule.Name) || !System.Text.RegularExpressions.Regex.IsMatch(rule.Color, "^#[0-9a-fA-F]{6}$") || rule.Tolerance is < 0 or > 441))
                throw new InvalidOperationException("Cada regra de cor precisa de personagem, cor hexadecimal e tolerância entre 0 e 441.");
            if (WorkingRegion.CharacterColorDetectionEnabled && WorkingRegion.ColorRules.Count == 0)
                throw new InvalidOperationException("Adicione ao menos uma associação de personagem e cor antes de ativar a detecção por cor.");
            if (WorkingRegion.CharacterDetectionEnabled && (string.IsNullOrWhiteSpace(WorkingRegion.CharacterDelimiter) || WorkingRegion.CharacterDelimiter.Trim().Length != 1))
                throw new InvalidOperationException("Informe um único caractere divisor, como ‘:’.");
            if (WorkingRegion.SpeakerEnabled && !ValidBox(WorkingRegion.SpeakerRegion))
                throw new InvalidOperationException("A área do nome precisa ficar dentro do frame e ter largura e altura maiores que zero.");
            if (CharacterProfiles.Any(profile => string.IsNullOrWhiteSpace(profile.Name)))
                throw new InvalidOperationException("Informe o nome de cada personagem cadastrado.");
            var normalized = CharacterProfiles.Select(profile => (profile.Alias.Trim().Length == 0 ? profile.Name : profile.Alias)
                .Trim().ToUpperInvariant()).ToArray();
            if (normalized.Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
                throw new InvalidOperationException("Os aliases internos (ou nomes sem alias) devem ser únicos nesta ROI.");
            foreach (var profile in CharacterProfiles)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(profile.Color, "^#[0-9a-fA-F]{6}$"))
                    throw new InvalidOperationException($"Informe uma cor hexadecimal válida para {profile.Name}.");
                if (profile.PhotoPath is not null && !new[] { ".jpg", ".jpeg", ".png", ".webp" }.Contains(Path.GetExtension(profile.PhotoPath), StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A foto precisa ser JPG, PNG ou WebP.");
                if (profile.AudioPath is not null && !new[] { ".mp3", ".wav" }.Contains(Path.GetExtension(profile.AudioPath), StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A referência de voz precisa ser MP3 ou WAV.");
            }

            if (CharacterProfiles.Count > 0 && !_profilesAvailable)
                throw new InvalidOperationException("A lista de personagens não pôde ser carregada. Tente novamente antes de salvar para preservar os perfis já existentes.");
            if (_profilesAvailable)
            {
                var saved = await _api.SaveRoiCharactersAsync(WorkingRegion.RoiId, CharacterProfiles);
                var byId = saved.ToDictionary(profile => profile.CharacterId, StringComparer.OrdinalIgnoreCase);
                foreach (var profile in CharacterProfiles)
                {
                    if (byId.TryGetValue(profile.CharacterId, out var persisted))
                    {
                        profile.PhotoName = persisted.PhotoName;
                        profile.PhotoBytes = persisted.PhotoBytes;
                        profile.PhotoUrl = persisted.PhotoUrl;
                        profile.SampleMp3Name = persisted.SampleMp3Name;
                        profile.SampleMp3Bytes = persisted.SampleMp3Bytes;
                    }
                    if (profile.PhotoPath is not null)
                    {
                        var uploaded = await _api.UploadRoiCharacterAssetAsync(profile.CharacterId, profile.PhotoPath, true);
                        profile.PhotoName = GetString(uploaded, "photo_name") ?? profile.PhotoName;
                        profile.PhotoBytes = GetLong(uploaded, "photo_bytes");
                        profile.PhotoUrl = GetString(uploaded, "photo_url");
                        profile.PhotoPath = null;
                    }
                    if (profile.AudioPath is not null)
                    {
                        var uploaded = await _api.UploadRoiCharacterAssetAsync(profile.CharacterId, profile.AudioPath, false);
                        profile.SampleMp3Name = GetString(uploaded, "sample_mp3_name") ?? profile.SampleMp3Name;
                        profile.SampleMp3Bytes = GetLong(uploaded, "sample_mp3_bytes");
                        profile.AudioPath = null;
                    }
                    if (profile.VoiceSelectionEnabled && !string.IsNullOrWhiteSpace(profile.DubbingCharacterId) &&
                        !string.Equals(profile.SelectedVoiceProfileId, profile.InitialVoiceProfileId, StringComparison.Ordinal))
                    {
                        await _api.AssignDubbingCharacterVoiceAsync(profile.DubbingCharacterId, profile.SelectedVoiceProfileId);
                        profile.InitialVoiceProfileId = profile.SelectedVoiceProfileId;
                    }
                }
            }
            DialogResult = true;
        }
        catch (Exception exception)
        {
            ErrorText.Text = exception.Message;
        }
        finally { _saving = false; }
    }

    private static bool ValidBox(CaptureRoiBox box) => box.X >= 0 && box.Y >= 0 && box.Width > 0 && box.Height > 0 && box.X + box.Width <= 100.0001 && box.Y + box.Height <= 100.0001;

    private static string? GetString(System.Text.Json.JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == System.Text.Json.JsonValueKind.String ? property.GetString() : null;

    private static long GetLong(System.Text.Json.JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.TryGetInt64(out var result) ? result : 0;
}
