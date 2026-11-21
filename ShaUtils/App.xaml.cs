using System;
using System.Linq;
using System.Windows;

namespace ShaUtils;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Load and apply the persisted theme before any windows are constructed.
        var savedTheme = ThemeManager.LoadSavedTheme();
        ThemeManager.ApplyTheme(savedTheme);

        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();

        var mainWindow = new MainWindow(args);
        mainWindow.Show();
    }
}