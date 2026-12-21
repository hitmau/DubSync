using System.Windows;

namespace DubSync.Desktop.Views;

public partial class WorkspaceNameWindow : Window
{
    public string WorkspaceName => NameInput.Text.Trim();

    public WorkspaceNameWindow() => InitializeComponent();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(WorkspaceName))
        {
            ErrorText.Text = "Informe um nome para salvar este workspace.";
            ErrorText.Visibility = Visibility.Visible;
            NameInput.Focus();
            return;
        }

        DialogResult = true;
    }
}
