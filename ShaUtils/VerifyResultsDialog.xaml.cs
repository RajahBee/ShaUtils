using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace ShaUtils;

/// <summary>
/// Displays a concise, vertically scrollable, drag-selectable summary report after a Verify operation completes,
/// with optional one-click access to reveal the saved full-drive verification log in Windows Explorer.
/// </summary>
public partial class VerifyResultsDialog : Window
{
    private const int MaxDisplayedItemsPerCategory = 500;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private string? _savedLogFilePath;
    private readonly string _fullReportText;

    /// <summary>Gets the directory chosen during the most recent save in this dialog, if any.</summary>
    public string? LastSavedDirectory { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="VerifyResultsDialog"/> class.
    /// </summary>
    /// <param name="totalVerified">Total number of files processed during verification.</param>
    /// <param name="totalMatches">Number of files whose computed SHA-256 hash matched the stored entry.</param>
    /// <param name="mismatches">Raw mismatch and read-error detail entries.</param>
    /// <param name="missingFromSha">Raw entries for files present on disk but absent from their <c>.sha256</c> file.</param>
    /// <param name="missingOnDisk">Raw entries for files listed in <c>.sha256</c> but missing on disk.</param>
    /// <param name="totalBytesHashed">Total bytes read and hashed during the verification phase.</param>
    /// <param name="hashingElapsed">Elapsed duration of the active hashing phase.</param>
    /// <param name="totalElapsed">Total elapsed wall-clock duration of the Verify operation.</param>
    /// <param name="savedLogFilePath">Full path of the saved full-drive verification log file, or <see langword="null"/> if none was written.</param>
    /// <param name="initialSaveDirectory">Last directory used to save a log or report file, if any.</param>
    public VerifyResultsDialog(
        int totalVerified,
        int totalMatches,
        IReadOnlyList<string> mismatches,
        IReadOnlyList<string> missingFromSha,
        IReadOnlyList<string> missingOnDisk,
        long totalBytesHashed,
        TimeSpan hashingElapsed,
        TimeSpan totalElapsed,
        string? savedLogFilePath,
        string? initialSaveDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(mismatches);
        ArgumentNullException.ThrowIfNull(missingFromSha);
        ArgumentNullException.ThrowIfNull(missingOnDisk);

        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);

        _savedLogFilePath = savedLogFilePath;
        LastSavedDirectory = initialSaveDirectory;

        int totalIssues = mismatches.Count + missingFromSha.Count + missingOnDisk.Count;
        if (totalIssues == 0)
        {
            HeaderTextBlock.Text = "Verification Complete — No Errors";
            HeaderTextBlock.SetResourceReference(ForegroundProperty, "LogSuccessBrush");
            Title = "Verification Complete";
        }
        else
        {
            string issueWord = totalIssues == 1 ? "Issue" : "Issues";
            HeaderTextBlock.Text = $"Verification Complete — {totalIssues:N0} {issueWord} Found";
            HeaderTextBlock.SetResourceReference(ForegroundProperty, "LogErrorBrush");
            Title = $"Verification Complete — {totalIssues:N0} {issueWord} Found";
        }

        // Keep an untruncated copy for saving to disk while capping displayed entries for UI responsiveness.
        _fullReportText = BuildReportText(
            totalVerified,
            totalMatches,
            mismatches,
            missingFromSha,
            missingOnDisk,
            totalBytesHashed,
            hashingElapsed,
            totalElapsed,
            savedLogFilePath,
            int.MaxValue);

        ReportTextBox.Text = BuildReportText(
            totalVerified,
            totalMatches,
            mismatches,
            missingFromSha,
            missingOnDisk,
            totalBytesHashed,
            hashingElapsed,
            totalElapsed,
            savedLogFilePath,
            MaxDisplayedItemsPerCategory);

        if (!string.IsNullOrWhiteSpace(savedLogFilePath) && File.Exists(savedLogFilePath))
        {
            ShowLogInExplorerButton.Visibility = Visibility.Visible;
        }
    }

    private static string BuildReportText(
        int totalVerified,
        int totalMatches,
        IReadOnlyList<string> mismatches,
        IReadOnlyList<string> missingFromSha,
        IReadOnlyList<string> missingOnDisk,
        long totalBytesHashed,
        TimeSpan hashingElapsed,
        TimeSpan totalElapsed,
        string? savedLogFilePath,
        int maxItemsPerCategory)
    {
        int totalIssues = mismatches.Count + missingFromSha.Count + missingOnDisk.Count;
        StringBuilder sb = new();

        if (totalIssues == 0)
        {
            sb.AppendLine($"Result:       All files matched ({totalMatches:N0} / {totalVerified:N0} verified, no errors)");
        }
        else
        {
            string issueWord = totalIssues == 1 ? "issue" : "issues";
            sb.AppendLine($"Result:       {totalIssues:N0} {issueWord} found ({totalMatches:N0} / {totalVerified:N0} matched)");
        }

        if (totalBytesHashed > 0)
        {
            double seconds = Math.Max(0.001, hashingElapsed.TotalSeconds);
            long bytesPerSec = (long)Math.Round(totalBytesHashed / seconds);
            double filesPerSec = totalVerified / seconds;
            sb.AppendLine($"Throughput:   {MainWindow.FormatFileSize(totalBytesHashed)} in {MainWindow.FormatElapsed(totalElapsed)} ({MainWindow.FormatFileSize(bytesPerSec)}/s • {filesPerSec:F1} files/s)");
        }
        else
        {
            sb.AppendLine($"Elapsed:      {MainWindow.FormatElapsed(totalElapsed)}");
        }

        AppendCategory(sb, "Hash Mismatches", mismatches, " (Hash mismatch)", maxItemsPerCategory);
        AppendCategory(sb, "Missing from .sha256", missingFromSha, " (Not found in .sha256 file)", maxItemsPerCategory);
        AppendCategory(sb, "Missing on Disk", missingOnDisk, " (File not found but in .sha256)", maxItemsPerCategory);

        if (!string.IsNullOrWhiteSpace(savedLogFilePath))
        {
            sb.AppendLine();
            sb.AppendLine("Full log saved to:");
            sb.Append("  ").AppendLine(savedLogFilePath);
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendCategory(StringBuilder sb, string heading, IReadOnlyList<string> rawEntries, string boilerplateSuffix, int maxItemsPerCategory)
    {
        if (rawEntries.Count == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine($"{heading} ({rawEntries.Count:N0})");

        var sorted = rawEntries
            .Select(entry => StripSuffix(entry, boilerplateSuffix))
            .OrderBy(entry => entry, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int toShow = Math.Min(sorted.Count, maxItemsPerCategory);
        for (int i = 0; i < toShow; i++)
        {
            sb.Append("  ").AppendLine(sorted[i]);
        }

        if (sorted.Count > toShow)
        {
            sb.AppendLine($"  ... and {sorted.Count - toShow:N0} more (see full log)");
        }
    }

    private static string StripSuffix(string value, string suffix)
    {
        return value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? value[..^suffix.Length]
            : value;
    }

    private void SaveResultsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save Verification Results",
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
            DefaultExt = ".txt",
            InitialDirectory = MainWindow.GetDefaultLogDirectory(LastSavedDirectory),
            FileName = $"ShaUtils comparison results {MainWindow.FormatFileTimestamp(DateTime.Now)}.txt"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, _fullReportText, Utf8NoBom);
            LastSavedDirectory = Path.GetDirectoryName(dialog.FileName);
            _savedLogFilePath = dialog.FileName;
            ShowLogInExplorerButton.Visibility = Visibility.Visible;
            SaveResultsButton.Content = "Saved!";
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show(this, $"Failed to save verification results: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ShowLogInExplorerButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_savedLogFilePath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_savedLogFilePath}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show(this, $"Could not open Explorer for the log file: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ReportTextBox.Text);
            CopyButton.Content = "Copied!";
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show(this, $"Failed to copy report to clipboard: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
