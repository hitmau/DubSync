using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;
using Microsoft.Win32;

namespace DubSync.Desktop.Views;

public enum ProjectDialogMode
{
    Create,
    Edit,
    Duplicate
}

public partial class CreateProjectWindow : Window
{
    private string? _coverData;

    public ProjectDialogMode Mode { get; }
    public bool OpenAfterCreate => Mode != ProjectDialogMode.Edit && OpenAfterCreateInput.IsChecked == true;
    public ProjectCreateRequest? Request { get; private set; }

    public CreateProjectWindow() : this(null, ProjectDialogMode.Create) { }

    public CreateProjectWindow(ProjectSummary? project, ProjectDialogMode mode)
    {
        InitializeComponent();
        Mode = mode;
        if (project is not null)
            ConfigureFromProject(project);
    }

    private void ConfigureFromProject(ProjectSummary project)
    {
        NameInput.Text = Mode == ProjectDialogMode.Duplicate ? $"{project.Name} - cópia" : project.Name;
        GameTitleInput.Text = project.GameTitle;
        GameVersionInput.Text = project.GameVersion ?? "";
        PlatformInput.Text = project.Platform;
        OriginalLanguageInput.Text = project.OriginalLanguage;
        CaptureLanguageInput.Text = project.CaptureLanguage;
        DubLanguageInput.Text = project.DubLanguage;
        NotesInput.Text = project.Notes;
        NarrativeInput.SelectedItem = NarrativeInput.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), project.NarrativeType, StringComparison.OrdinalIgnoreCase))
            ?? NarrativeInput.Items.OfType<ComboBoxItem>().Last();

        if (Mode == ProjectDialogMode.Edit)
        {
            Title = "Editar informações · DubSync";
            EyebrowText.Text = "CONFIGURAÇÕES DO PROJETO";
            TitleText.Text = "Editar informações";
            SubtitleText.Text = "Atualize os dados que identificam e organizam este projeto.";
            SubmitButton.Content = "Salvar alterações";
            OpenAfterCreateInput.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(project.CoverUrl))
            {
                try
                {
                    CoverPreview.Source = new BitmapImage(new Uri(project.CoverUrl));
                    CoverPreview.Visibility = Visibility.Visible;
                    CoverHint.Visibility = Visibility.Collapsed;
                }
                catch (UriFormatException) { }
            }
        }
        else
        {
            Title = "Duplicar configuração · DubSync";
            EyebrowText.Text = "NOVO PROJETO A PARTIR DE MODELO";
            TitleText.Text = "Duplicar configuração";
            SubtitleText.Text = "Ajuste os dados para criar outro projeto; o original e suas sessões permanecem intactos.";
            SubmitButton.Content = "Criar projeto";
        }
    }

    private void ChooseCover_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Escolher capa do projeto",
            Filter = "Imagens|*.png;*.jpg;*.jpeg;*.webp|Todos os arquivos|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;

        var file = new FileInfo(picker.FileName);
        if (file.Length > 8 * 1024 * 1024)
        {
            ShowError("A imagem da capa deve ter no máximo 8 MB.");
            return;
        }

        var bytes = File.ReadAllBytes(file.FullName);
        var extension = file.Extension.ToLowerInvariant();
        var mime = extension switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
        _coverData = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        var image = new BitmapImage();
        using (var stream = new MemoryStream(bytes))
        {
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
        }
        CoverPreview.Source = image;
        CoverPreview.Visibility = Visibility.Visible;
        CoverHint.Visibility = Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NameInput.Text.Trim();
        var gameTitle = GameTitleInput.Text.Trim();
        if (name.Length == 0 || gameTitle.Length == 0)
        {
            ShowError("Informe o nome do projeto e o título do jogo.");
            return;
        }

        var original = OriginalLanguageInput.Text.Trim();
        var capture = CaptureLanguageInput.Text.Trim();
        var dub = DubLanguageInput.Text.Trim();
        var languagePattern = new Regex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$");
        if (!languagePattern.IsMatch(original) || !languagePattern.IsMatch(capture) || !languagePattern.IsMatch(dub))
        {
            ShowError("Use códigos de idioma como en, pt-BR ou es-MX.");
            return;
        }

        var narrative = (NarrativeInput.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "unknown";
        Request = new ProjectCreateRequest
        {
            Name = name,
            GameTitle = gameTitle,
            Slug = CreateSlug(name),
            GameVersion = GameVersionInput.Text.Trim(),
            Platform = PlatformInput.Text.Trim(),
            NarrativeType = narrative,
            OriginalLanguage = original,
            CaptureLanguage = capture,
            DubLanguage = dub,
            Notes = NotesInput.Text.Trim(),
            CoverData = _coverData
        };
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static string CreateSlug(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder();
        foreach (var character in normalized)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        var slug = builder.ToString().Trim('-');
        return slug.Length > 96 ? slug[..96].TrimEnd('-') : slug;
    }
}
