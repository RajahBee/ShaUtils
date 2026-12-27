using System.Windows;

namespace ShaUtils;

/// <summary>
/// Confirmation dialog for installing, updating, or removing ShaUtils from the Windows Start Menu.
/// </summary>
public partial class StartMenuDialog : Window
{
    /// <summary>Gets a value indicating whether the user opted to save a copy to the Downloads folder.</summary>
    public bool MoveToDownloadsChecked => DownloadsFolderCheckBox.IsChecked ?? false;

    /// <summary>
    /// Initializes a new instance of the <see cref="StartMenuDialog"/> class.
    /// </summary>
    public StartMenuDialog()
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);
    }

    /// <summary>
    /// Configures the dialog for adding ShaUtils to the Start Menu.
    /// </summary>
    public void ConfigureForInstall()
    {
        Title = "Add ShaUtils to Start Menu?";
        TitleTextBlock.Text = "Add ShaUtils to Start Menu?";
        MessageTextBlock.Text = "This copies the app to your local programs folder and creates a shortcut.\n\n" +
                                "• You can safely delete this original file after copying.\n" +
                                "• To uninstall later, open the app from the Start Menu and select \"Remove from Start Menu\".";
        DownloadsFolderCheckBox.Visibility = Visibility.Collapsed;
        ConfirmButton.Content = "Add";
        CancelButton.Content = "Cancel";
    }

    /// <summary>
    /// Configures the dialog for updating the installed Start Menu copy either manually or via the startup prompt.
    /// </summary>
    /// <param name="currentVersion">Version of the currently running executable, if known.</param>
    /// <param name="installedVersion">Version of the existing Start Menu executable, if known.</param>
    /// <param name="isStartupPrompt"><see langword="true"/> when triggered automatically at startup for a newer build; <see langword="false"/> for a manual menu action.</param>
    public void ConfigureForUpdate(Version? currentVersion = null, Version? installedVersion = null, bool isStartupPrompt = false)
    {
        if (isStartupPrompt)
        {
            Title = "Newer Version Detected";
            TitleTextBlock.Text = "Newer Version Detected — Update Start Menu?";
            MessageTextBlock.Text = currentVersion != null && installedVersion != null
                ? $"You are running ShaUtils v{currentVersion}, which is newer than your Start Menu version (v{installedVersion}).\n\nWould you like to update the Start Menu copy now?"
                : "You are running a newer version of ShaUtils than your Start Menu copy.\n\nWould you like to update the Start Menu copy now?";
            CancelButton.Content = "Not Now";
        }
        else
        {
            Title = "Update Start Menu Version?";
            TitleTextBlock.Text = "Update Start Menu Version?";
            MessageTextBlock.Text = currentVersion != null && installedVersion != null
                ? $"This will replace the Start Menu copy of ShaUtils (v{installedVersion}) with the currently running version (v{currentVersion}) and refresh the shortcut."
                : "This will replace the Start Menu copy of ShaUtils with the currently running version and refresh the shortcut.";
            CancelButton.Content = "Cancel";
        }

        DownloadsFolderCheckBox.Content = "Save a copy of the previous Start Menu version to your Downloads folder";
        DownloadsFolderCheckBox.IsChecked = true;
        DownloadsFolderCheckBox.Visibility = Visibility.Visible;
        ConfirmButton.Content = "Update";
    }

    /// <summary>
    /// Configures the dialog for removing ShaUtils from the Start Menu.
    /// </summary>
    public void ConfigureForUninstall()
    {
        Title = "Remove ShaUtils from Start Menu?";
        TitleTextBlock.Text = "Remove ShaUtils from Start Menu?";
        MessageTextBlock.Text = "This will remove the shortcut and delete this installed copy of the program.";
        DownloadsFolderCheckBox.Content = "Move a copy of the program to your Downloads folder (so you don't lose it)";
        DownloadsFolderCheckBox.IsChecked = true;
        DownloadsFolderCheckBox.Visibility = Visibility.Visible;
        ConfirmButton.Content = "Remove";
        CancelButton.Content = "Cancel";
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
