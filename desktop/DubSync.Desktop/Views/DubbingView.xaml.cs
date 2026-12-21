using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;
using Microsoft.Web.WebView2.Core;

namespace DubSync.Desktop.Views;

public partial class DubbingView : UserControl
{
    private readonly Uri _moduleUri;
    private readonly DispatcherTimer _readyTimer = new() { Interval = TimeSpan.FromSeconds(75) };
    private bool _handlersAttached;
    private bool _browserReady;
    private bool _loadFailed;
    private bool _expectDubbingReady = true;
    private readonly string _label;

    /// <summary>Hosts a project page of the local web UI (Dublagem by default, or Integração).</summary>
    public DubbingView(DubSyncApiClient api, ProjectSummary project, string module = "dubbing", string label = "Dublagem")
    {
        InitializeComponent();
        _label = label;
        _expectDubbingReady = module == "dubbing";
        _moduleUri = new Uri(api.BaseAddress,
            $"projects/{Uri.EscapeDataString(project.ProjectId)}/{module}?desktop=1");
        StatusHeading.Text = $"Abrindo {label}";
        StatusDetail.Text = $"Conectando à {label} local do projeto…";
        _readyTimer.Tick += (_, _) =>
        {
            _readyTimer.Stop();
            if (!_browserReady && !_loadFailed && _expectDubbingReady)
                ShowError($"A {_label} demorou para carregar", "A tela ainda não ficou pronta. Tente novamente.");
        };
        Loaded += DubbingView_Loaded;
    }

    private async void DubbingView_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeBrowserAsync();
    }

    private async Task InitializeBrowserAsync()
    {
        if (_browserReady && ModuleBrowser.CoreWebView2 is not null && ModuleBrowser.Source == _moduleUri)
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        RetryButton.Visibility = Visibility.Collapsed;
        LoadingProgress.Visibility = Visibility.Visible;
        StatusHeading.Text = $"Abrindo {_label}";
        StatusDetail.Text = $"Conectando à {_label} local do projeto…";
        LoadingOverlay.Visibility = Visibility.Visible;

        try
        {
            await ModuleBrowser.EnsureCoreWebView2Async();
            var browser = ModuleBrowser.CoreWebView2
                ?? throw new InvalidOperationException("O navegador interno não ficou disponível.");
            browser.Settings.AreDefaultContextMenusEnabled = true;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.IsWebMessageEnabled = true;
            if (!_handlersAttached)
            {
                browser.NavigationStarting += Browser_NavigationStarting;
                browser.NavigationCompleted += Browser_NavigationCompleted;
                browser.WebMessageReceived += Browser_WebMessageReceived;
                browser.NewWindowRequested += Browser_NewWindowRequested;
                _handlersAttached = true;
            }

            if (ModuleBrowser.Source is null || ModuleBrowser.Source != _moduleUri)
                ModuleBrowser.Source = _moduleUri;
        }
        catch (Exception exception)
        {
            ShowError($"Não foi possível abrir a {_label}",
                $"Confira se o serviço local do DubSync está em execução. Detalhe: {exception.Message}");
        }
    }

    private void Browser_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target))
            return;

        if (string.Equals(target.Scheme, _moduleUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(target.Authority, _moduleUri.Authority, StringComparison.OrdinalIgnoreCase))
        {
            // Keep every page inside the app in embedded mode (no duplicated web header).
            if (target.AbsolutePath.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase) &&
                !target.Query.Contains("desktop=1", StringComparison.Ordinal))
            {
                e.Cancel = true;
                var separator = string.IsNullOrEmpty(target.Query) ? "?" : "&";
                ModuleBrowser.CoreWebView2?.Navigate(target.GetLeftPart(UriPartial.Path) + target.Query + separator + "desktop=1" + target.Fragment);
                return;
            }
            _readyTimer.Stop();
            _browserReady = false;
            _loadFailed = false;
            _expectDubbingReady = target.AbsolutePath.TrimEnd('/').EndsWith("/dubbing", StringComparison.OrdinalIgnoreCase);
            LoadingOverlay.Visibility = Visibility.Visible;
            RetryButton.Visibility = Visibility.Collapsed;
            LoadingProgress.Visibility = Visibility.Visible;
            StatusHeading.Text = $"Abrindo {(_expectDubbingReady ? "Dublagem" : _label)}";
            StatusDetail.Text = "Carregando a tela do projeto…";
            return;
        }

        e.Cancel = true;
        if (target.Scheme is not ("http" or "https"))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ShowError("Não foi possível abrir o link", exception.Message);
        }
    }

    private void Browser_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
        {
            if (!_expectDubbingReady || _browserReady)
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
                return;
            }
            if (!_loadFailed)
            {
                StatusDetail.Text = "Carregando personagens, falas e fila de produção…";
                _readyTimer.Start();
            }
            return;
        }

        ShowError($"Não foi possível carregar a {_label}",
            $"O serviço local não concluiu o carregamento (código {e.WebErrorStatus}). Tente novamente.");
    }

    private void Browser_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_expectDubbingReady || !Uri.TryCreate(e.Source, UriKind.Absolute, out var source) ||
            !string.Equals(source.Scheme, _moduleUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(source.Authority, _moduleUri.Authority, StringComparison.OrdinalIgnoreCase))
            return;
        string message;
        try { message = e.TryGetWebMessageAsString(); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { return; }
        if (message == "dubsync:dubbing-ready")
        {
            _readyTimer.Stop();
            _browserReady = true;
            _loadFailed = false;
            LoadingOverlay.Visibility = Visibility.Collapsed;
        }
        else if (message.StartsWith("dubsync:dubbing-error:", StringComparison.Ordinal))
        {
            _readyTimer.Stop();
            _loadFailed = true;
            ShowError("Não foi possível carregar a Dublagem", message[22..]);
        }
    }

    private void Browser_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var target))
            return;

        if (string.Equals(target.Scheme, _moduleUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(target.Authority, _moduleUri.Authority, StringComparison.OrdinalIgnoreCase))
        {
            ModuleBrowser.CoreWebView2?.Navigate(target.AbsoluteUri);
            return;
        }

        if (target.Scheme is "http" or "https")
        {
            try
            {
                Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                ShowError("Não foi possível abrir o link", exception.Message);
            }
        }
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (ModuleBrowser.CoreWebView2 is not null)
            ModuleBrowser.Reload();
        else
            await InitializeBrowserAsync();
    }

    private void ShowError(string heading, string detail)
    {
        StatusHeading.Text = heading;
        StatusDetail.Text = detail;
        LoadingProgress.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Visible;
        LoadingOverlay.Visibility = Visibility.Visible;
    }
}
