using System.Windows;

namespace ShaUtils;

public partial class StartMenuDialog : Window
{
    public bool MoveToDownloadsChecked => DownloadsFolderCheckBox.IsChecked ?? false;

    public StartMenuDialog()
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);
    }

    public void ConfigureForInstall()
    {
        Title = "Add ShaUtils to Start Menu?";
        TitleTextBlock.Text = "Add ShaUtils to Start Menu?";
        MessageTextBlock.Text = "This copies the app to your local programs folder and creates a shortcut.\n\n" +
                                "• You can safely delete this original file after copying.\n" +
                                "• To uninstall later, open the app from the Start Menu and select \"Remove from Start Menu\".";
        DownloadsFolderCheckBox.Visibility = Visibility.Collapsed;
        ConfirmButton.Content = "Add";
    }

    public void ConfigureForUpdate()
    {
        Title = "Update Start Menu Version?";
        TitleTextBlock.Text = "Update Start Menu Version?";
        MessageTextBlock.Text = "This will replace the Start Menu copy of ShaUtils with the currently running version and refresh the shortcut.";
        DownloadsFolderCheckBox.Content = "Save a copy of the previous Start Menu version to your Downloads folder";
        DownloadsFolderCheckBox.IsChecked = true;
        DownloadsFolderCheckBox.Visibility = Visibility.Visible;
        ConfirmButton.Content = "Update";
    }

    public void ConfigureForUninstall()
    {
        Title = "Remove ShaUtils from Start Menu?";
        TitleTextBlock.Text = "Remove ShaUtils from Start Menu?";
        MessageTextBlock.Text = "This will remove the shortcut and delete this installed copy of the program.";
        DownloadsFolderCheckBox.Content = "Move a copy of the program to your Downloads folder (so you don't lose it)";
        DownloadsFolderCheckBox.IsChecked = true;
        DownloadsFolderCheckBox.Visibility = Visibility.Visible;
        ConfirmButton.Content = "Remove";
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
