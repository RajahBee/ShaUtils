using System.Windows;

namespace ShaUtils;

/// <summary>
/// Specifies how quickly an in-progress hashing operation should stop when confirmed in <see cref="CancelOperationDialog"/>.
/// </summary>
public enum CancelStopMode
{
    FinishActiveFiles = 0,
    AbortImmediately = 1
}

/// <summary>
/// Operation-aware confirmation dialog shown when the user clicks Cancel during a hashing operation.
/// Lets the user choose between finishing active files or aborting immediately, optionally keeping or
/// discarding completed <c>.sha256</c> progress, or resuming via Keep Running.
/// </summary>
public partial class CancelOperationDialog : Window
{
    /// <summary>Gets the stop timing selected by the user.</summary>
    public CancelStopMode SelectedStopMode { get; private set; } = CancelStopMode.FinishActiveFiles;

    /// <summary>Gets a value indicating whether completed hashes from this run should be saved.</summary>
    public bool SaveCompletedHashes { get; private set; } = true;

    /// <summary>
    /// Initializes a new instance of the <see cref="CancelOperationDialog"/> class.
    /// </summary>
    /// <param name="operationTitle">Short name of the running operation (e.g., <c>Create/Update Operation</c>).</param>
    /// <param name="statusSummary">Live progress summary displayed above the stop options.</param>
    /// <param name="showSaveSha256Option"><see langword="true"/> to show the save/discard <c>.sha256</c> checkbox; <see langword="false"/> for read-only operations.</param>
    /// <param name="saveOptionSubtext">Optional custom explanatory text under the save/discard checkbox.</param>
    public CancelOperationDialog(
        string operationTitle,
        string statusSummary,
        bool showSaveSha256Option,
        string? saveOptionSubtext = null)
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);

        HeaderTextBlock.Text = $"Cancel {operationTitle}?";
        StatusSummaryTextBlock.Text = statusSummary;
        SaveOptionsGroupBox.Visibility = showSaveSha256Option ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(saveOptionSubtext))
        {
            SaveOptionSubtextTextBlock.Text = saveOptionSubtext;
        }
    }

    private void StopOperationButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedStopMode = RbAbortImmediately.IsChecked == true
            ? CancelStopMode.AbortImmediately
            : CancelStopMode.FinishActiveFiles;
        SaveCompletedHashes = SaveCompletedHashesCheckBox.IsChecked == true;
        DialogResult = true;
        Close();
    }

    private void KeepRunningButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
