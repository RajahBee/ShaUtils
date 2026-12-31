using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace ShaUtils;

/// <summary>
/// Captures counts of items intentionally excluded during a Verify operation (system/sync folders,
/// locked live-OS files, cloud-only placeholders, and optionally skipped large VM/backup files).
/// </summary>
/// <param name="ExcludedFolders">Number of excluded system, volume-metadata, or sync-cache folders skipped without descending into them.</param>
/// <param name="LockedOsFiles">Number of always-locked active-OS files skipped.</param>
/// <param name="CloudPlaceholderFiles">Number of un-downloaded cloud-only placeholder stubs skipped.</param>
/// <param name="LargeFiles">Number of virtualization or backup image files skipped when the large-file filter was checked.</param>
public readonly record struct VerifySkipSummary(
    int ExcludedFolders,
    int LockedOsFiles,
    int CloudPlaceholderFiles,
    int LargeFiles)
{
    /// <summary>Gets a value indicating whether at least one item was intentionally skipped.</summary>
    public bool HasAny => ExcludedFolders > 0 || LockedOsFiles > 0 || CloudPlaceholderFiles > 0 || LargeFiles > 0;

    /// <summary>
    /// Formats all non-zero skip counts into a compact, comma-separated human-readable summary.
    /// </summary>
    /// <returns>A summary string describing each non-zero skipped category.</returns>
    public string FormatSummary()
    {
        List<string> parts = [];
        if (ExcludedFolders > 0)
        {
            parts.Add($"{ExcludedFolders:N0} {(ExcludedFolders == 1 ? "system/sync folder" : "system/sync folders")}");
        }

        if (LockedOsFiles > 0)
        {
            parts.Add($"{LockedOsFiles:N0} {(LockedOsFiles == 1 ? "locked OS file" : "locked OS files")}");
        }

        if (CloudPlaceholderFiles > 0)
        {
            parts.Add($"{CloudPlaceholderFiles:N0} {(CloudPlaceholderFiles == 1 ? "cloud-only file" : "cloud-only files")}");
        }

        if (LargeFiles > 0)
        {
            parts.Add($"{LargeFiles:N0} {(LargeFiles == 1 ? "large VM/backup file" : "large VM/backup files")}");
        }

        return string.Join(", ", parts);
    }
}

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
    /// <param name="totalSelected">Total number of selected files processed during verification.</param>
    /// <param name="totalMatches">Number of files whose computed SHA-256 hash matched the stored entry.</param>
    /// <param name="mismatches">Paths of files whose computed hash differed from the stored <c>.sha256</c> entry.</param>
    /// <param name="readErrors">Entries for files that had a <c>.sha256</c> entry but failed to read or hash.</param>
    /// <param name="withoutShaEntry">Paths of files present on disk without a <c>.sha256</c> entry (not hashed).</param>
    /// <param name="missingOnDisk">Paths of files listed in <c>.sha256</c> that were missing on disk during verification.</param>
    /// <param name="inaccessibleFolders">Paths of selected folders that could not be enumerated due to permission errors.</param>
    /// <param name="skipSummary">Counts of intentionally excluded folders and files skipped during verification.</param>
    /// <param name="totalBytesHashed">Total bytes read and hashed during the verification phase.</param>
    /// <param name="hashingElapsed">Elapsed duration of the active hashing phase.</param>
    /// <param name="totalElapsed">Total elapsed wall-clock duration of the Verify operation.</param>
    /// <param name="workerThreads">Number of worker threads used during hashing.</param>
    /// <param name="savedLogFilePath">Full path of the saved summary verification log file, or <see langword="null"/> if none was written.</param>
    /// <param name="initialSaveDirectory">Last directory used to save a log or report file, if any.</param>
    public VerifyResultsDialog(
        int totalSelected,
        int totalMatches,
        IReadOnlyList<string> mismatches,
        IReadOnlyList<string> readErrors,
        IReadOnlyList<string> withoutShaEntry,
        IReadOnlyList<string> missingOnDisk,
        IReadOnlyList<string> inaccessibleFolders,
        VerifySkipSummary skipSummary,
        long totalBytesHashed,
        TimeSpan hashingElapsed,
        TimeSpan totalElapsed,
        int workerThreads,
        string? savedLogFilePath,
        string? initialSaveDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(mismatches);
        ArgumentNullException.ThrowIfNull(readErrors);
        ArgumentNullException.ThrowIfNull(withoutShaEntry);
        ArgumentNullException.ThrowIfNull(missingOnDisk);
        ArgumentNullException.ThrowIfNull(inaccessibleFolders);

        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);

        _savedLogFilePath = savedLogFilePath;
        LastSavedDirectory = initialSaveDirectory;

        // 1. Classify outcome into three severity tiers: all matched, uncovered-only warnings, or integrity errors.
        int totalIntegrityErrors = mismatches.Count + readErrors.Count + missingOnDisk.Count + inaccessibleFolders.Count;
        int totalWithoutSha = withoutShaEntry.Count;
        if (totalIntegrityErrors == 0 && totalWithoutSha == 0)
        {
            HeaderTextBlock.Text = "Verification Complete — All Files Matched";
            HeaderTextBlock.SetResourceReference(ForegroundProperty, "LogSuccessBrush");
            Title = "Verification Complete — All Files Matched";
        }
        else if (totalIntegrityErrors == 0)
        {
            HeaderTextBlock.Text = $"Verification Complete — All Covered Files Matched ({totalWithoutSha:N0} Without .sha256 Entry)";
            HeaderTextBlock.SetResourceReference(ForegroundProperty, "LogWarningBrush");
            Title = $"Verification Complete — {totalWithoutSha:N0} Without .sha256 Entry";
        }
        else
        {
            string errorWord = totalIntegrityErrors == 1 ? "Integrity Error" : "Integrity Errors";
            string unverifiedSuffix = totalWithoutSha > 0 ? $", {totalWithoutSha:N0} Without .sha256 Entry" : string.Empty;
            HeaderTextBlock.Text = $"Verification Complete — {totalIntegrityErrors:N0} {errorWord}{unverifiedSuffix}";
            HeaderTextBlock.SetResourceReference(ForegroundProperty, "LogErrorBrush");
            Title = $"Verification Complete — {totalIntegrityErrors:N0} {errorWord}";
        }

        // 2. Keep an untruncated copy for saving to disk while capping displayed entries for UI responsiveness.
        _fullReportText = BuildReportText(
            totalSelected,
            totalMatches,
            mismatches,
            readErrors,
            withoutShaEntry,
            missingOnDisk,
            inaccessibleFolders,
            skipSummary,
            totalBytesHashed,
            hashingElapsed,
            totalElapsed,
            workerThreads,
            savedLogFilePath,
            int.MaxValue);

        ReportTextBox.Text = BuildReportText(
            totalSelected,
            totalMatches,
            mismatches,
            readErrors,
            withoutShaEntry,
            missingOnDisk,
            inaccessibleFolders,
            skipSummary,
            totalBytesHashed,
            hashingElapsed,
            totalElapsed,
            workerThreads,
            savedLogFilePath,
            MaxDisplayedItemsPerCategory);

        if (!string.IsNullOrWhiteSpace(savedLogFilePath) && File.Exists(savedLogFilePath))
        {
            ShowLogInExplorerButton.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Formats the verification summary block and grouped category lists for display or export.
    /// </summary>
    /// <param name="totalSelected">Total number of selected files processed.</param>
    /// <param name="totalMatches">Number of files whose hashes matched.</param>
    /// <param name="mismatches">Paths with hash mismatches.</param>
    /// <param name="readErrors">Files that failed to read or hash.</param>
    /// <param name="withoutShaEntry">Paths lacking a <c>.sha256</c> entry.</param>
    /// <param name="missingOnDisk">Paths listed in <c>.sha256</c> but missing on disk.</param>
    /// <param name="inaccessibleFolders">Paths of selected folders blocked by permission errors.</param>
    /// <param name="skipSummary">Counts of intentionally excluded folders and files skipped during verification.</param>
    /// <param name="totalBytesHashed">Total bytes hashed across checked files.</param>
    /// <param name="hashingElapsed">Elapsed duration of active hashing.</param>
    /// <param name="totalElapsed">Total wall-clock elapsed duration.</param>
    /// <param name="workerThreads">Number of worker threads used during hashing.</param>
    /// <param name="savedLogFilePath">Optional path to the saved drive-root summary log.</param>
    /// <param name="maxItemsPerCategory">Maximum number of paths emitted per category.</param>
    /// <returns>Formatted plain-text report suitable for monospace display or file export.</returns>
    private static string BuildReportText(
        int totalSelected,
        int totalMatches,
        IReadOnlyList<string> mismatches,
        IReadOnlyList<string> readErrors,
        IReadOnlyList<string> withoutShaEntry,
        IReadOnlyList<string> missingOnDisk,
        IReadOnlyList<string> inaccessibleFolders,
        VerifySkipSummary skipSummary,
        long totalBytesHashed,
        TimeSpan hashingElapsed,
        TimeSpan totalElapsed,
        int workerThreads,
        string? savedLogFilePath,
        int maxItemsPerCategory)
    {
        int totalIntegrityErrors = mismatches.Count + readErrors.Count + missingOnDisk.Count + inaccessibleFolders.Count;
        int totalCheckedAgainstSha = totalMatches + mismatches.Count + readErrors.Count;

        // 1. Right-align counts across the summary block so the totals reconcile visually in Consolas.
        string selectedText = totalSelected.ToString("N0");
        string checkedText = totalCheckedAgainstSha.ToString("N0");
        string withoutShaText = withoutShaEntry.Count.ToString("N0");
        string missingDiskText = missingOnDisk.Count.ToString("N0");
        string inaccessibleText = inaccessibleFolders.Count.ToString("N0");
        int numWidth = Math.Max(
            Math.Max(selectedText.Length, checkedText.Length),
            Math.Max(withoutShaText.Length, missingDiskText.Length));
        if (inaccessibleFolders.Count > 0)
        {
            numWidth = Math.Max(numWidth, inaccessibleText.Length);
        }

        string checkedBreakdown = FormatCheckedBreakdown(totalCheckedAgainstSha, totalMatches, mismatches.Count, readErrors.Count);

        StringBuilder sb = new();
        sb.AppendLine($"{"Selected Files:",-30} {selectedText.PadLeft(numWidth)}");
        sb.AppendLine($"{"  Checked against .sha256:",-30} {checkedText.PadLeft(numWidth)}  {checkedBreakdown}");
        sb.AppendLine($"{"  Files without .sha256 entry:",-30} {withoutShaText.PadLeft(numWidth)}  (not hashed)");
        sb.AppendLine($"{"  Missing on disk:",-30} {missingDiskText.PadLeft(numWidth)}");
        if (inaccessibleFolders.Count > 0)
        {
            sb.AppendLine($"{"Inaccessible folders:",-30} {inaccessibleText.PadLeft(numWidth)}  (permission denied)");
        }

        if (skipSummary.HasAny)
        {
            sb.AppendLine($"{"Skipped (excluded):",-30} {skipSummary.FormatSummary()}");
        }

        sb.AppendLine();

        if (totalBytesHashed > 0)
        {
            double seconds = Math.Max(0.001, hashingElapsed.TotalSeconds);
            long bytesPerSec = (long)Math.Round(totalBytesHashed / seconds);
            string threadLabel = workerThreads == 1 ? "1 thread" : $"{workerThreads} threads";
            sb.AppendLine($"{"Throughput:",-30} {MainWindow.FormatFileSize(bytesPerSec)}/s ({MainWindow.FormatFileSize(totalBytesHashed)} in {MainWindow.FormatElapsed(hashingElapsed)}, {threadLabel})");
        }
        else
        {
            sb.AppendLine($"{"Elapsed:",-30} {MainWindow.FormatElapsed(totalElapsed)}");
        }

        // 2. Group integrity errors separately from unverified files so real failures stand out immediately.
        if (totalIntegrityErrors > 0)
        {
            sb.AppendLine();
            sb.AppendLine("=== Integrity Errors ===");
            AppendCategory(sb, "Hash Mismatches", "file content differs from stored .sha256 hash", mismatches, maxItemsPerCategory);
            AppendCategory(sb, "Read Errors", "could not read or hash file", readErrors, maxItemsPerCategory);
            AppendCategory(sb, "Missing on Disk", "listed in .sha256 but not found on disk", missingOnDisk, maxItemsPerCategory);
            AppendCategory(sb, "Inaccessible Folders", "permission denied — folder could not be read", inaccessibleFolders, maxItemsPerCategory);
        }

        if (withoutShaEntry.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("=== Unverified Files ===");
            AppendCategory(sb, "Files without a .sha256 entry", "not hashed", withoutShaEntry, maxItemsPerCategory);
        }

        if (totalIntegrityErrors == 0 && withoutShaEntry.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("All checked files matched their stored .sha256 hashes with no errors.");
        }

        if (!string.IsNullOrWhiteSpace(savedLogFilePath))
        {
            sb.AppendLine();
            sb.AppendLine("Summary log saved to:");
            sb.Append("  ").AppendLine(savedLogFilePath);
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Formats the parenthetical breakdown displayed beside the count of files checked against <c>.sha256</c> manifests.
    /// </summary>
    /// <param name="totalChecked">Total files checked against a manifest entry.</param>
    /// <param name="matched">Count of files whose hash matched.</param>
    /// <param name="mismatches">Count of files whose hash differed.</param>
    /// <param name="readErrors">Count of files that failed to read or hash.</param>
    /// <returns>A parenthetical summary string.</returns>
    private static string FormatCheckedBreakdown(int totalChecked, int matched, int mismatches, int readErrors)
    {
        if (totalChecked == 0)
        {
            return "(none — no selected files had a .sha256 entry)";
        }

        string mismatchWord = mismatches == 1 ? "hash mismatch" : "hash mismatches";
        string breakdown = $"{matched:N0} matched, {mismatches:N0} {mismatchWord}";
        if (readErrors > 0)
        {
            string readErrorWord = readErrors == 1 ? "read error" : "read errors";
            breakdown += $", {readErrors:N0} {readErrorWord}";
        }

        return $"({breakdown})";
    }

    /// <summary>
    /// Appends a sorted, optionally truncated section of file entries to the verification report.
    /// </summary>
    /// <param name="sb">Destination string builder.</param>
    /// <param name="heading">Category heading text.</param>
    /// <param name="description">Brief explanation appended after the count.</param>
    /// <param name="entries">Entries belonging to this category.</param>
    /// <param name="maxItemsPerCategory">Maximum entries to display before emitting a truncation notice.</param>
    private static void AppendCategory(StringBuilder sb, string heading, string description, IReadOnlyList<string> entries, int maxItemsPerCategory)
    {
        if (entries.Count == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine($"{heading} ({entries.Count:N0}) — {description}");

        var sorted = entries
            .OrderBy(entry => entry, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int toShow = Math.Min(sorted.Count, maxItemsPerCategory);
        for (int i = 0; i < toShow; i++)
        {
            sb.Append("  ").AppendLine(sorted[i]);
        }

        if (sorted.Count > toShow)
        {
            sb.AppendLine($"  ... and {sorted.Count - toShow:N0} more (use \"Save Results...\" for complete list)");
        }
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
