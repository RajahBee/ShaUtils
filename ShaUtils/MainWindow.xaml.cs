using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
namespace ShaUtils;

// --- NEW: Progress Reporting Classes for Incremental Hashing ---

public class WorkerSlot : INotifyPropertyChanged
{
    public int SlotId { get; set; }

    public string FileName
    {
        get;
        set { field = value; OnPropertyChanged(); }
    } = "Idle";

    public string FileSize
    {
        get;
        set { field = value; OnPropertyChanged(); }
    } = string.Empty;

    public string StatusText
    {
        get;
        set { field = value; OnPropertyChanged(); }
    } = string.Empty;

    public int ProgressPercentage
    {
        get;
        set { field = value; OnPropertyChanged(); }
    }

    public bool ShowProgressBar
    {
        get;
        set
        {
            field = value;
            ProgressBarVisibility = value ? Visibility.Visible : Visibility.Collapsed;
            OnPropertyChanged();
        }
    }

    public Visibility ProgressBarVisibility
    {
        get;
        private set { field = value; OnPropertyChanged(); }
    } = Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public void Clear()
    {
        FileName = "Idle";
        FileSize = string.Empty;
        StatusText = string.Empty;
        ProgressPercentage = 0;
        ShowProgressBar = false;
    }
}

public class ProgressReport
{
    public enum ReportType { OverallFileCompleted, SlotUpdate, StatusMessage }
    public enum SlotUpdateType { Started, InProgress, Finished }

    public ReportType Type { get; set; }
    public int SlotIndex { get; set; }

    // For OverallFileCompleted
    public int OverallProgress { get; set; }
    public long OverallBytesProcessed { get; set; }

    // For SlotUpdate
    public SlotUpdateType UpdateType { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string FileSize { get; set; } = string.Empty;
    public long FullFileSize { get; set; }
    public int ProgressPercentage { get; set; }
    public string StatusText { get; set; } = string.Empty;
    // For StatusMessage
    public string Message { get; set; } = string.Empty;
    public bool IsBold { get; set; }
}


// --- Existing Classes (With Modifications) ---
public class FileSystemNodeData
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public long FileSize { get; set; }
    public bool IsExplicitlySelected { get; set; }
    public bool ShouldBeExpanded { get; set; }

    /// <summary>Gets or sets the count of excluded system, volume-metadata, or sync-cache child folders skipped directly under this directory.</summary>
    public int SkippedExcludedDirCount { get; set; }

    /// <summary>Gets or sets the count of un-downloaded cloud-only placeholder files skipped directly under this directory.</summary>
    public int SkippedCloudFileCount { get; set; }

    /// <summary>Gets or sets the count of always-locked active-OS files skipped directly under this directory.</summary>
    public int SkippedLockedOsFileCount { get; set; }

    /// <summary>Gets or sets a value indicating whether enumerating this directory failed with <see cref="UnauthorizedAccessException"/>.</summary>
    public bool IsAccessDenied { get; set; }

    public List<FileSystemNodeData> ChildrenData { get; set; } = [];
}

public class FileSystemItem : DependencyObject
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public ObservableCollection<FileSystemItem> Children { get; set; }
    public bool IsDirectory { get; set; }
    public long FileSize { get; set; }

    /// <summary>
    /// Gets the formatted file size label for file nodes, or an empty string for directory nodes.
    /// </summary>
    public string FormattedFileSize => IsDirectory ? string.Empty : MainWindow.FormatFileSize(FileSize);

    public bool HasDummyChild { get; set; }

    /// <summary>Gets or sets the count of excluded system, volume-metadata, or sync-cache child folders skipped directly under this directory.</summary>
    public int SkippedExcludedDirCount { get; set; }

    /// <summary>Gets or sets the count of un-downloaded cloud-only placeholder files skipped directly under this directory.</summary>
    public int SkippedCloudFileCount { get; set; }

    /// <summary>Gets or sets the count of always-locked active-OS files skipped directly under this directory.</summary>
    public int SkippedLockedOsFileCount { get; set; }

    /// <summary>Gets or sets a value indicating whether enumerating this directory failed with <see cref="UnauthorizedAccessException"/>.</summary>
    public bool IsAccessDenied { get; set; }

    public bool? IsChecked { get => (bool?)GetValue(IsCheckedProperty); set => SetValue(IsCheckedProperty, value); }
    public static readonly DependencyProperty IsCheckedProperty = DependencyProperty.Register("IsChecked", typeof(bool?), typeof(FileSystemItem), new PropertyMetadata(false, OnIsCheckedChanged));
    public bool IsExpanded { get => (bool)GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register("IsExpanded", typeof(bool), typeof(FileSystemItem), new PropertyMetadata(false));
    public FileSystemItem? Parent { get; set; }
    public FileSystemItem() { Children = []; }

    internal static bool _isUpdatingCheckState;
    internal static event Action? CheckStateChanged;

    private static void OnIsCheckedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FileSystemItem item)
        {
            return;
        }

        if (item.IsUpdatingParentCheckState)
        {
            return;
        }

        if (_isUpdatingCheckState)
        {
            return;
        }

        _isUpdatingCheckState = true;
        // Skip per-node wait cursor churn during programmatic tree expansion; outer operations manage their own steady wait cursor.
        using IDisposable? waitCursor = MainWindow.IsProgrammaticallyUpdatingTree ? null : MainWindow.EnterWaitCursor();
        try
        {
            bool? newValue = (bool?)e.NewValue;
            if (newValue.HasValue)
            {
                var stack = new Stack<FileSystemItem>(item.Children);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    if (current.IsChecked != newValue)
                    {
                        current.IsChecked = newValue;
                    }

                    if (current.Children.Count > 0 && !current.HasDummyChild)
                    {
                        foreach (var child in current.Children)
                        {
                            stack.Push(child);
                        }
                    }
                }
            }

            var parent = item.Parent;
            while (parent != null)
            {
                parent.UpdateParentCheckState();
                parent = parent.Parent;
            }
        }
        finally
        {
            _isUpdatingCheckState = false;
        }

        if (!MainWindow.IsProgrammaticallyUpdatingTree)
        {
            CheckStateChanged?.Invoke();
        }
    }


    internal bool IsUpdatingParentCheckState { get; set; }

    internal void UpdateParentCheckState()
    {
        if (IsDirectory && HasDummyChild)
        {
            return;
        }

        if (Children.Count == 0)
        {
            return;
        }

        bool? allChildrenChecked = true;
        bool? allChildrenUnchecked = true;
        foreach (var child in Children)
        {
            if (child.IsChecked == true)
            {
                allChildrenUnchecked = false;
            }
            else if (child.IsChecked == false)
            {
                allChildrenChecked = false;
            }
            else { allChildrenChecked = false; allChildrenUnchecked = false; break; }
        }
        bool? newState = allChildrenChecked == true ? true : (allChildrenUnchecked == true ? false : null);
        if (IsChecked != newState)
        {
            IsUpdatingParentCheckState = true;
            IsChecked = newState;
            IsUpdatingParentCheckState = false;
        }
    }

    /// <summary>
    /// Toggles only the direct file children of this directory without modifying any subdirectory
    /// subtrees, then refreshes this node's and its ancestors' indeterminate/checked states.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if direct files were checked, <see langword="false"/> if they were unchecked,
    /// or <see langword="null"/> if this directory contains no direct files.
    /// </returns>
    internal bool? ToggleDirectFilesOnly()
    {
        List<FileSystemItem> directFiles = [.. Children.Where(c => !c.IsDirectory)];
        if (directFiles.Count == 0)
        {
            return null;
        }

        // Check all direct files if any are unchecked or indeterminate; otherwise uncheck them all.
        bool targetState = directFiles.Any(f => f.IsChecked != true);

        _isUpdatingCheckState = true;
        using IDisposable? waitCursor = MainWindow.IsProgrammaticallyUpdatingTree ? null : MainWindow.EnterWaitCursor();
        try
        {
            foreach (FileSystemItem file in directFiles)
            {
                if (file.IsChecked != targetState)
                {
                    file.IsChecked = targetState;
                }
            }

            UpdateParentCheckState();

            FileSystemItem? parent = Parent;
            while (parent != null)
            {
                parent.UpdateParentCheckState();
                parent = parent.Parent;
            }
        }
        finally
        {
            _isUpdatingCheckState = false;
        }

        if (!MainWindow.IsProgrammaticallyUpdatingTree)
        {
            CheckStateChanged?.Invoke();
        }

        return targetState;
    }
}

public partial class MainWindow : Window
{
    public static bool IsProgrammaticallyUpdatingTree { get; set; }

    private static int _waitCursorDepth;

    /// <summary>
    /// Enters a reference-counted wait cursor scope on the UI thread so nested operations keep a steady
    /// <see cref="Cursors.Wait"/> cursor until the outermost scope finishes.
    /// </summary>
    /// <returns>A disposable scope token that restores the previous cursor when the last scope exits.</returns>
    internal static IDisposable EnterWaitCursor()
    {
        if (_waitCursorDepth++ == 0)
        {
            Mouse.OverrideCursor = Cursors.Wait;
        }

        return new WaitCursorScope();
    }

    private sealed class WaitCursorScope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_waitCursorDepth > 0 && --_waitCursorDepth == 0)
            {
                Mouse.OverrideCursor = null;
            }
        }
    }

    private readonly IEnumerable<string> _initialPaths;
    private readonly HashSet<string> _explicitlySelectedPaths;
    private bool _isInitialLoadComplete;
    private bool _isRightClickToggling;

    private CancellationTokenSource? _cancellationTokenSource;
    private CancellationTokenSource? _forceCancellationTokenSource;
    private enum CancellationState { NotCancelled, GracefulCancelRequested, ForcedCancelRequested }
    private enum ActiveOperationKind { None, CreateUpdate, Verify, CompareFolders, CompareFoldersWithShaWrite, ExistingShaActions, CountEntries, Benchmark }
    private CancellationState _cancellationState = CancellationState.NotCancelled;
    private ActiveOperationKind _activeOperation = ActiveOperationKind.None;
    private bool _isPreHashingPhase;
    private ManualResetEventSlim? _pauseGate;
    private int _activeWorkerCount;
    private bool _saveProgressOnCancel = true;
    private CreateRunTracker? _activeCreateTracker;
    private int _compareProcessedCount;
    private readonly ObservableCollection<WorkerSlot> _workerSlots = [];
    private int _totalFilesProcessed;
    private string? _lastCompareFolder1;
    private string? _lastCompareFolder2;
    private string? _lastSavedLogDirectory;
    private static readonly long LargeFileThreshold = 20 * 1024 * 1024; // 20 MB
    private static readonly long UiProgressThrottleTicks = Stopwatch.Frequency / 20; // 50 ms (~20 updates/sec)
    private static readonly long OverallByteProgressThrottleTicks = Stopwatch.Frequency / 4; // 250 ms (~4 updates/sec)

    /// <summary>
    /// Thread-safe throttle check that allows at most one UI update per <see cref="UiProgressThrottleTicks"/> window.
    /// </summary>
    /// <param name="lastTicks">Shared <see cref="Stopwatch"/> timestamp of the last emitted UI update.</param>
    /// <returns><see langword="true"/> if this caller won the right to emit the next update; otherwise, <see langword="false"/>.</returns>
    private static bool TryConsumeThrottleWindow(ref long lastTicks)
    {
        return TryConsumeThrottleWindow(ref lastTicks, UiProgressThrottleTicks);
    }

    /// <summary>
    /// Thread-safe throttle check that allows at most one UI update per <paramref name="intervalTicks"/> window.
    /// </summary>
    /// <param name="lastTicks">Shared <see cref="Stopwatch"/> timestamp of the last emitted UI update.</param>
    /// <param name="intervalTicks">Minimum elapsed <see cref="Stopwatch"/> ticks required between updates.</param>
    /// <returns><see langword="true"/> if this caller won the right to emit the next update; otherwise, <see langword="false"/>.</returns>
    private static bool TryConsumeThrottleWindow(ref long lastTicks, long intervalTicks)
    {
        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref lastTicks);
        return now - last >= intervalTicks &&
               Interlocked.CompareExchange(ref lastTicks, now, last) == last;
    }

    /// <summary>
    /// Switches <see cref="OverallProgressBar"/> into indeterminate marquee mode and displays
    /// <paramref name="message"/> for discovery phases whose total count is not yet known.
    /// </summary>
    /// <param name="message">Status label displayed over the progress bar.</param>
    private void SetIndeterminateOverallProgress(string message)
    {
        OverallProgressBar.IsIndeterminate = true;
        OverallProgressText.Text = message;
    }

    /// <summary>
    /// Switches <see cref="OverallProgressBar"/> into determinate mode for directory-based
    /// <c>.sha256</c> checking phases and displays <paramref name="text"/>.
    /// </summary>
    /// <param name="checkedDirs">Number of directories checked so far.</param>
    /// <param name="totalDirs">Total number of unique directories scheduled to check.</param>
    /// <param name="text">Formatted progress summary displayed over the progress bar.</param>
    private void UpdateDirectoryCheckProgress(int checkedDirs, int totalDirs, string text)
    {
        OverallProgressBar.IsIndeterminate = false;
        OverallProgressBar.Maximum = Math.Max(1, totalDirs);
        OverallProgressBar.Value = Math.Min(checkedDirs, OverallProgressBar.Maximum);
        OverallProgressText.Text = text;
    }

    /// <summary>
    /// Updates <see cref="OverallProgressBar"/> and <see cref="OverallProgressText"/> on the UI thread.
    /// When <paramref name="showByteProgress"/> is <see langword="true"/>, the bar tracks completed bytes
    /// (falling back to item count when <paramref name="totalBytes"/> is zero) and formats both counts with
    /// comma separators and spaced slashes.
    /// </summary>
    /// <param name="completedCount">Number of files, pairs, or directories completed so far.</param>
    /// <param name="totalCount">Total number of files, pairs, or directories planned for the operation.</param>
    /// <param name="itemUnit">Plural noun phrase describing what is counted (e.g., <c>files hashed</c>).</param>
    /// <param name="completedBytes">Bytes processed so far across finished and in-flight reads.</param>
    /// <param name="totalBytes">Total planned bytes for the operation.</param>
    /// <param name="showByteProgress"><see langword="true"/> to display byte progress and drive the bar by bytes.</param>
    private void UpdateOverallProgress(
        int completedCount,
        int totalCount,
        string itemUnit,
        long completedBytes = 0,
        long totalBytes = 0,
        bool showByteProgress = false)
    {
        OverallProgressBar.IsIndeterminate = false;

        if (showByteProgress)
        {
            long clampedBytes = totalBytes > 0
                ? Math.Clamp(completedBytes, 0, totalBytes)
                : Math.Max(0, completedBytes);

            if (totalBytes > 0)
            {
                OverallProgressBar.Maximum = totalBytes;
                OverallProgressBar.Value = clampedBytes;
            }
            else
            {
                OverallProgressBar.Maximum = Math.Max(1, totalCount);
                OverallProgressBar.Value = totalCount == 0 ? 1 : Math.Min(completedCount, totalCount);
            }

            OverallProgressText.Text =
                $"{completedCount:N0} / {totalCount:N0} {itemUnit}, {FormatFileSize(clampedBytes)} / {FormatFileSize(totalBytes)} finished";
            return;
        }

        OverallProgressBar.Maximum = Math.Max(1, totalCount);
        OverallProgressBar.Value = totalCount == 0 ? 1 : Math.Min(completedCount, totalCount);
        OverallProgressText.Text = $"{completedCount:N0} / {totalCount:N0} {itemUnit}";
    }

    /// <summary>
    /// Lightweight per-worker adapter that stamps <see cref="ProgressReport.SlotIndex"/> onto
    /// forwarded reports without allocating a new <see cref="Progress{T}"/> instance for every file.
    /// </summary>
    /// <param name="slotIndex">Worker slot index to assign.</param>
    /// <param name="inner">Underlying UI-thread progress sink.</param>
    private sealed class SlotProgressForwarder(int slotIndex, IProgress<ProgressReport> inner) : IProgress<ProgressReport>
    {
        public void Report(ProgressReport value)
        {
            value.SlotIndex = slotIndex;
            inner.Report(value);
        }
    }

    private static readonly string SystemDriveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? string.Empty;
    private static readonly string SystemDriveRootTrimmed = string.IsNullOrEmpty(SystemDriveRoot)
        ? string.Empty
        : Path.TrimEndingDirectorySeparator(SystemDriveRoot);
    private static readonly string SystemUsersDirectory = string.IsNullOrEmpty(SystemDriveRoot)
        ? string.Empty
        : Path.Combine(SystemDriveRoot, "Users");

    // Windows cloud Files On-Demand placeholder flags: FILE_ATTRIBUTE_OFFLINE | RECALL_ON_OPEN | RECALL_ON_DATA_ACCESS.
    private const FileAttributes CloudPlaceholderAttributes =
        FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    // Volume metadata folders created by Windows/macOS at the root of every formatted drive.
    private static readonly HashSet<string> EveryDriveRootExcludedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information",
        ".Trashes", ".Spotlight-V100", ".fseventsd"
    };

    // Active Windows OS folders skipped only at the booted system drive root (never on restored backups on other drives).
    private static readonly HashSet<string> SystemDriveRootExcludedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData",
        "Recovery", "Config.Msi", "MSOCache", "PerfLogs",
        "Windows.old", "WindowsApps", "WpSystem", "WUDownloadCache",
        "$WinREAgent", "$SysReset", "$GetCurrent", "$WINDOWS.~BT", "$WINDOWS.~WS"
    };

    // Built-in Windows system-managed profiles under <SystemDriveRoot>Users\ that contain no user data and are ACL-locked.
    private static readonly HashSet<string> SystemUsersExcludedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "WsiAccount", "WDAGUtilityAccount"
    };

    // Volatile per-user cache/config subtree skipped only under the active OS drive's Users\<user>\ directory.
    private static readonly HashSet<string> SystemUserProfileExcludedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppData"
    };

    // Ephemeral sync-client staging/cache folders and NAS recycle bins skipped at any depth on all drives.
    private static readonly HashSet<string> SyncCacheFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dropbox.cache", ".tmp.drivedownload", "OneDriveTemp",
        ".SynologyWorkingDirectory", "#recycle", "@eaDir"
    };

    // Kernel-locked files at the active OS drive root that cannot be read while Windows is running.
    private static readonly HashSet<string> SystemDriveRootLockedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "swapfile.sys", "hiberfil.sys"
    };

    // Broad read-only benchmark discovery exclusions so sampling avoids OS, sync, cache, and locked files.
    private static readonly HashSet<string> BenchmarkExcludedFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", ".Trashes", ".Spotlight-V100", ".fseventsd",
        "Windows", "Program Files", "Program Files (x86)", "ProgramData",
        "Recovery", "Config.Msi", "MSOCache", "PerfLogs",
        "Windows.old", "WindowsApps", "WpSystem", "WUDownloadCache",
        "$WinREAgent", "$SysReset", "$GetCurrent", "$WINDOWS.~BT", "$WINDOWS.~WS",
        "WsiAccount", "WDAGUtilityAccount",
        "AppData", "OneDrive", "Dropbox", "Google Drive", "iCloudDrive",
        "node_modules", ".cache",
        ".dropbox.cache", ".tmp.drivedownload", "OneDriveTemp",
        ".SynologyWorkingDirectory", "#recycle", "@eaDir"
    };

    private static readonly HashSet<string> BenchmarkExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "swapfile.sys", "hiberfil.sys", "DumpStack.log", "DumpStack.log.tmp"
    };

    private static readonly HashSet<string> LargeFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tibx", ".mrimg", ".vhd", ".vhdx", ".vmdk", ".vdi"
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="directoryPath"/> is a drive or volume root (for example, <c>C:\</c>).
    /// </summary>
    /// <param name="directoryPath">Directory path to test.</param>
    /// <returns><see langword="true"/> if <paramref name="directoryPath"/> matches its path root; otherwise <see langword="false"/>.</returns>
    private static bool IsDriveRoot(string directoryPath)
    {
        string? root = Path.GetPathRoot(directoryPath);
        return !string.IsNullOrEmpty(root)
            && string.Equals(
                Path.TrimEndingDirectorySeparator(directoryPath),
                Path.TrimEndingDirectorySeparator(root),
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="directoryPath"/> is the root of the active booted Windows drive.
    /// </summary>
    /// <param name="directoryPath">Directory path to test.</param>
    /// <returns><see langword="true"/> only when <paramref name="directoryPath"/> equals <see cref="SystemDriveRoot"/>; otherwise <see langword="false"/>.</returns>
    private static bool IsSystemDriveRoot(string directoryPath)
    {
        return !string.IsNullOrEmpty(SystemDriveRootTrimmed)
            && string.Equals(
                Path.TrimEndingDirectorySeparator(directoryPath),
                SystemDriveRootTrimmed,
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> resides on the active booted Windows drive.
    /// </summary>
    /// <param name="path">File or directory path to test.</param>
    /// <returns><see langword="true"/> if <paramref name="path"/> shares the root of <see cref="SystemDriveRoot"/>; otherwise <see langword="false"/>.</returns>
    private static bool IsOnSystemDrive(string path)
    {
        if (string.IsNullOrEmpty(SystemDriveRootTrimmed))
        {
            return false;
        }

        string? root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root)
            && string.Equals(
                Path.TrimEndingDirectorySeparator(root),
                SystemDriveRootTrimmed,
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="directoryPath"/> is the active OS drive's
    /// <c>Users</c> directory (for example, <c>C:\Users</c>).
    /// </summary>
    /// <param name="directoryPath">Directory path to test.</param>
    /// <returns><see langword="true"/> if <paramref name="directoryPath"/> equals <see cref="SystemUsersDirectory"/>; otherwise <see langword="false"/>.</returns>
    private static bool IsSystemUsersDirectory(string directoryPath)
    {
        return !string.IsNullOrEmpty(SystemUsersDirectory)
            && string.Equals(
                Path.TrimEndingDirectorySeparator(directoryPath),
                SystemUsersDirectory,
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="directoryPath"/> is an immediate user profile
    /// directory under the active OS drive's <c>Users</c> folder (for example, <c>C:\Users\roger</c>).
    /// </summary>
    /// <param name="directoryPath">Directory path to test.</param>
    /// <returns><see langword="true"/> if <paramref name="directoryPath"/>'s parent equals <see cref="SystemUsersDirectory"/>; otherwise <see langword="false"/>.</returns>
    private static bool IsSystemUserProfileDir(string directoryPath)
    {
        if (string.IsNullOrEmpty(SystemUsersDirectory))
        {
            return false;
        }

        string trimmed = Path.TrimEndingDirectorySeparator(directoryPath);
        string? parent = Path.GetDirectoryName(trimmed);
        return !string.IsNullOrEmpty(parent)
            && string.Equals(
                Path.TrimEndingDirectorySeparator(parent),
                SystemUsersDirectory,
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="attributes"/> mark a cloud-only placeholder stub
    /// whose contents are not stored locally (reading it would trigger a cloud download).
    /// </summary>
    /// <param name="attributes">Windows file attributes for the file entry.</param>
    /// <returns><see langword="true"/> if any cloud placeholder flag is set; otherwise <see langword="false"/>.</returns>
    private static bool IsCloudPlaceholder(FileAttributes attributes)
    {
        return (attributes & CloudPlaceholderAttributes) != 0;
    }

    /// <summary>
    /// Evaluates whether a subdirectory <paramref name="dirName"/> inside <paramref name="parentDir"/> should
    /// be excluded using volume-root, live-OS-drive-root, built-in system account, live-OS-user-profile, and sync-cache scopes.
    /// </summary>
    /// <param name="parentDir">Directory containing <paramref name="dirName"/>.</param>
    /// <param name="dirName">Bare name of the child directory.</param>
    /// <returns><see langword="true"/> if the directory should be skipped; otherwise <see langword="false"/>.</returns>
    private static bool ShouldExcludeDirectory(string parentDir, ReadOnlySpan<char> dirName)
    {
        if (SyncCacheFolderNames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(dirName))
        {
            return true;
        }

        if (IsDriveRoot(parentDir))
        {
            if (EveryDriveRootExcludedFolders.GetAlternateLookup<ReadOnlySpan<char>>().Contains(dirName))
            {
                return true;
            }

            if (IsSystemDriveRoot(parentDir) &&
                SystemDriveRootExcludedFolders.GetAlternateLookup<ReadOnlySpan<char>>().Contains(dirName))
            {
                return true;
            }
        }
        else if (IsSystemUsersDirectory(parentDir) &&
                 SystemUsersExcludedFolders.GetAlternateLookup<ReadOnlySpan<char>>().Contains(dirName))
        {
            return true;
        }
        else if (IsSystemUserProfileDir(parentDir) &&
                 SystemUserProfileExcludedFolders.GetAlternateLookup<ReadOnlySpan<char>>().Contains(dirName))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Evaluates whether a file name inside <paramref name="parentDir"/> is a permanently locked live-OS file
    /// on the active booted Windows drive.
    /// </summary>
    /// <param name="parentDir">Directory containing <paramref name="fileName"/>.</param>
    /// <param name="fileName">Bare name of the file.</param>
    /// <returns><see langword="true"/> if the file name matches an active-OS locked file; otherwise <see langword="false"/>.</returns>
    private static bool ShouldExcludeFileName(string parentDir, ReadOnlySpan<char> fileName)
    {
        return IsOnSystemDrive(parentDir)
            && (IsSystemDriveRoot(parentDir)
                ? SystemDriveRootLockedFileNames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(fileName)
                    || fileName.Equals("DumpStack.log", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("DumpStack.log.", StringComparison.OrdinalIgnoreCase)
                : IsSystemUserProfileDir(parentDir)
                    && fileName.StartsWith("ntuser.dat", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Evaluates whether a file entry should be excluded because it is a cloud-only placeholder stub
    /// or an always-locked live-OS file on the active booted Windows drive.
    /// </summary>
    /// <param name="parentDir">Directory containing <paramref name="fileName"/>.</param>
    /// <param name="fileName">Bare name of the file.</param>
    /// <param name="attributes">Windows file attributes for the file entry.</param>
    /// <returns><see langword="true"/> if the file should be skipped; otherwise <see langword="false"/>.</returns>
    private static bool ShouldExcludeFile(string parentDir, ReadOnlySpan<char> fileName, FileAttributes attributes)
    {
        return IsCloudPlaceholder(attributes) || ShouldExcludeFileName(parentDir, fileName);
    }

    /// <summary>
    /// Determines whether a checked tree node is an eligible data file for hashing, verification, or entry counting.
    /// </summary>
    /// <param name="item">Checked tree node returned by <see cref="GetCheckedItems"/>.</param>
    /// <param name="skipLargeFiles"><see langword="true"/> to exclude virtualization and backup image extensions in <see cref="LargeFileExtensions"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="item"/> should be processed; otherwise <see langword="false"/>.</returns>
    private static bool IsEligibleCheckedFile(FileSystemItem item, bool skipLargeFiles)
    {
        return !item.IsDirectory
            && !item.FullPath.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)
            && !(Path.GetDirectoryName(item.FullPath) is string parentDir && ShouldExcludeFileName(parentDir, item.Name))
            && (!skipLargeFiles || !LargeFileExtensions.Contains(Path.GetExtension(item.Name)));
    }

    private const string WindowTagline = "A toolkit for .sha256 hash files";
    private readonly string _baseTitle = "ShaUtils";
    private string FullWindowTitle => $"{_baseTitle}     {WindowTagline}";
    private DriveComboBoxItem? _selectedDriveItem;
    private int _selectedThreadCount = GetSystemMaxThreads();
    private bool _isRefreshingDrives;
    private CancellationTokenSource? _shaCountCts;
    private int _shaCountGeneration;
    private int? _lastExistingShaCount;
    private static readonly long ShaCountUpdateIntervalTicks = Stopwatch.Frequency / 2; // 500 ms

    public MainWindow() : this([]) { }

    public MainWindow(IEnumerable<string> selectedPaths)
    {
        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);

        // Restore the persisted vertical pane split ratio before initial layout.
        ApplyPaneSplitRatio(ThemeManager.LoadSavedPaneSplitRatio());

        // Sync the Settings -> Theme menu checkmarks to the active theme.
        UpdateThemeMenuChecks(ThemeManager.CurrentTheme);

        // Capture the normal versioned title and indicate initialization until async drive/tree loading finishes.
        var versionAttr = typeof(MainWindow).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "CustomVersion");
        _baseTitle = versionAttr != null ? $"ShaUtils Ver. {versionAttr.Value}" : "ShaUtils";
        Title = $"{_baseTitle}: Initializing...";

        _initialPaths = selectedPaths;
        _explicitlySelectedPaths = new HashSet<string>(selectedPaths.Select(p => p.Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), StringComparer.OrdinalIgnoreCase);
        ActiveTasksItemsControl.ItemsSource = _workerSlots;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            InitializeStartMenuButton();
            FileSystemItem.CheckStateChanged += OnTreeCheckStateChanged;

            InitializeThreadCountMenu();

            string? initialDriveRoot = _initialPaths.Any()
                ? Path.GetPathRoot(_initialPaths.First())
                : null;
            await RefreshDrivesAsync(initialDriveRoot, isInitialLoad: true);
        }
        finally
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            Title = FullWindowTitle;
        }

        // Check for a newer running build compared to the Start Menu copy only after the main window is fully drawn.
        await CheckForNewerStartMenuUpdateAsync();
    }

    /// <summary>
    /// Applies proportional star heights to the top Directories pane and bottom Status Log pane.
    /// </summary>
    /// <param name="ratio">Fraction of shared height allocated to the top Directories pane; clamped to <c>[0.05, 0.95]</c>.</param>
    private void ApplyPaneSplitRatio(double ratio)
    {
        double clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.05, 0.95) : 0.5;
        DirectoriesRow.Height = new GridLength(clamped, GridUnitType.Star);
        StatusLogRow.Height = new GridLength(1.0 - clamped, GridUnitType.Star);
    }

    /// <summary>
    /// Resets the vertical pane split to an even 50/50 ratio and persists it if not already centered.
    /// </summary>
    private void ResetPaneSplitToMiddle()
    {
        double totalHeight = DirectoriesRow.ActualHeight + StatusLogRow.ActualHeight;
        if (totalHeight > 0 && Math.Abs((DirectoriesRow.ActualHeight / totalHeight) - 0.5) < 0.005)
        {
            return;
        }

        ApplyPaneSplitRatio(0.5);
        ThemeManager.SavePaneSplitRatio(0.5);
    }

    /// <summary>
    /// Normalizes the dragged row heights back into proportional star units and persists the split ratio.
    /// </summary>
    /// <param name="sender">The horizontal pane <see cref="GridSplitter"/>.</param>
    /// <param name="e">Drag completion event arguments.</param>
    private void MainPaneSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        double totalHeight = DirectoriesRow.ActualHeight + StatusLogRow.ActualHeight;
        if (totalHeight <= 0)
        {
            return;
        }

        double ratio = Math.Clamp(DirectoriesRow.ActualHeight / totalHeight, 0.05, 0.95);
        ApplyPaneSplitRatio(ratio);
        ThemeManager.SavePaneSplitRatio(ratio);
    }

    /// <summary>
    /// Intercepts double-clicks on the splitter bar before <see cref="Thumb"/> mouse capture starts a drag,
    /// resetting the panes to a 50/50 split.
    /// </summary>
    /// <param name="sender">The horizontal pane <see cref="GridSplitter"/>.</param>
    /// <param name="e">Mouse button event arguments.</param>
    private void MainPaneSplitter_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ResetPaneSplitToMiddle();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Escapes underscores so dynamic text (such as drive volume labels) renders literally
    /// instead of being consumed by WPF as a menu access-key marker.
    /// </summary>
    /// <param name="text">Raw display label to place in a <see cref="HeaderedItemsControl.Header"/>.</param>
    /// <returns>The label with every underscore doubled.</returns>
    private static string EscapeMenuAccessKey(string text) => text.Replace("_", "__", StringComparison.Ordinal);

    /// <summary>
    /// Probes available drives off the UI thread, rebuilds the <c>Drive [...] -&gt; Select Drive</c> menu,
    /// and loads the preferred (or first available) drive's directory tree.
    /// </summary>
    /// <param name="preferredDriveRoot">Optional drive root path (for example <c>"O:\\"</c>) to keep selected after refreshing.</param>
    /// <param name="isInitialLoad"><see langword="true"/> during window startup to log an initialization message.</param>
    private async Task RefreshDrivesAsync(string? preferredDriveRoot, bool isInitialLoad = false)
    {
        if (_isRefreshingDrives || _activeOperation != ActiveOperationKind.None)
        {
            return;
        }

        _isRefreshingDrives = true;
        SelectDriveMenuItem.IsEnabled = false;
        RefreshDrivesMenuItem.IsEnabled = false;
        BenchmarkDriveMenuItem.IsEnabled = false;

        try
        {
            // Yield once before probing drives so WPF paints the window/log immediately instead of freezing.
            LogMessage(isInitialLoad ? "Initializing drives..." : "Refreshing drives...");
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);

            // Probe DriveInfo.IsReady and VolumeLabel off the UI thread (slow network/optical/sleeping USB drives cannot freeze UI).
            var driveItems = await Task.Run(() =>
                DriveInfo.GetDrives()
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(d => new DriveComboBoxItem(d))
                    .ToList());

            DriveComboBoxItem? selectedItem = null;
            if (!string.IsNullOrEmpty(preferredDriveRoot))
            {
                selectedItem = driveItems.FirstOrDefault(d => d.Drive.Name.Equals(preferredDriveRoot, StringComparison.OrdinalIgnoreCase));
            }
            selectedItem ??= driveItems.FirstOrDefault();

            PopulateDriveMenu(driveItems, selectedItem);

            if (selectedItem != null)
            {
                await LoadSelectedDriveAsync(selectedItem.Drive);
            }
            else
            {
                SelectedItemsTreeView.ItemsSource = null;
                BenchmarkDriveMenuItem.IsEnabled = false;
                LogMessage("No drives available.");
            }
        }
        finally
        {
            _isRefreshingDrives = false;
            if (_activeOperation == ActiveOperationKind.None)
            {
                SelectDriveMenuItem.IsEnabled = true;
                RefreshDrivesMenuItem.IsEnabled = true;
            }
        }
    }

    /// <summary>
    /// Populates the <c>Select Drive</c> submenu with live drive items and updates the top-level
    /// <c>Drive [...]</c> header to reflect the active selection.
    /// </summary>
    /// <param name="driveItems">Ordered list of discovered system drives.</param>
    /// <param name="selectedItem">The drive to mark as currently selected, or <see langword="null"/> if none exist.</param>
    private void PopulateDriveMenu(List<DriveComboBoxItem> driveItems, DriveComboBoxItem? selectedItem)
    {
        SelectDriveMenuItem.Items.Clear();
        foreach (var item in driveItems)
        {
            var menuItem = new MenuItem
            {
                Header = EscapeMenuAccessKey(item.DisplayName),
                Tag = item,
                IsChecked = ReferenceEquals(item, selectedItem)
            };
            menuItem.Click += SelectDriveItem_Click;
            SelectDriveMenuItem.Items.Add(menuItem);
        }

        UpdateActiveDriveMenuState(selectedItem);
    }

    /// <summary>
    /// Records the active drive, syncs checkmarks across <c>Select Drive</c>, and updates
    /// the top-level <c>Drive [...]</c> header.
    /// </summary>
    /// <param name="selectedItem">The newly active drive item, or <see langword="null"/> if no drive is selected.</param>
    private void UpdateActiveDriveMenuState(DriveComboBoxItem? selectedItem)
    {
        _selectedDriveItem = selectedItem;
        foreach (object entry in SelectDriveMenuItem.Items)
        {
            if (entry is MenuItem mi)
            {
                mi.IsChecked = ReferenceEquals(mi.Tag, selectedItem);
            }
        }

        if (selectedItem != null)
        {
            string driveLetter = selectedItem.Drive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            DriveMenu.Header = $"_Drive [{driveLetter}]";
        }
        else
        {
            DriveMenu.Header = "_Drive [none]";
        }
    }

    private sealed class DriveComboBoxItem
    {
        public DriveInfo Drive { get; }
        public string DisplayName { get; }

        public DriveComboBoxItem(DriveInfo drive)
        {
            Drive = drive;

            string name = drive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string display = name;
            try
            {
                if (drive.IsReady && !string.IsNullOrWhiteSpace(drive.VolumeLabel))
                {
                    display = $"{name} ({drive.VolumeLabel})";
                }
            }
            catch
            {
            }

            DisplayName = display;
        }
    }

    /// <summary>
    /// Handles selecting a drive from the <c>Drive [...] -&gt; Select Drive</c> submenu and reloads
    /// its thread profile and directory tree.
    /// </summary>
    /// <param name="sender">The clicked drive <see cref="MenuItem"/> carrying a <see cref="DriveComboBoxItem"/> tag.</param>
    /// <param name="e">Routed click event arguments.</param>
    private async void SelectDriveItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: DriveComboBoxItem selected }
            || _activeOperation != ActiveOperationKind.None
            || _isRefreshingDrives)
        {
            return;
        }

        UpdateActiveDriveMenuState(selected);
        await LoadSelectedDriveAsync(selected.Drive);
    }

    /// <summary>
    /// Re-scans connected drives while preserving the currently selected drive when it is still present.
    /// </summary>
    /// <param name="sender">The <c>Refresh Drives</c> menu item.</param>
    /// <param name="e">Routed click event arguments.</param>
    private async void RefreshDrivesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await RefreshDrivesAsync(_selectedDriveItem?.Drive.Name);
    }

    /// <summary>
    /// Unsubscribes static tree notifications and cancels any active background <c>.sha256</c> count scan on close.
    /// </summary>
    /// <param name="e">Window close event data.</param>
    protected override void OnClosed(EventArgs e)
    {
        DismissRightClickNotice();
        FileSystemItem.CheckStateChanged -= OnTreeCheckStateChanged;
        CancelExistingShaCountScan();
        base.OnClosed(e);
    }

    /// <summary>
    /// Dismisses any open right-click notice popup when the window loses focus so it cannot stay orphaned over other apps.
    /// </summary>
    /// <param name="e">Event arguments.</param>
    protected override void OnDeactivated(EventArgs e)
    {
        DismissRightClickNotice();
        base.OnDeactivated(e);
    }

    /// <summary>
    /// Dismisses any open right-click notice popup when the window is moved so it does not lag behind its anchor checkbox.
    /// </summary>
    /// <param name="e">Event arguments.</param>
    protected override void OnLocationChanged(EventArgs e)
    {
        DismissRightClickNotice();
        base.OnLocationChanged(e);
    }

    /// <summary>
    /// Dismisses any open right-click notice popup when the window is resized so it stays aligned with the layout.
    /// </summary>
    /// <param name="sizeInfo">Size change details.</param>
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        DismissRightClickNotice();
        base.OnRenderSizeChanged(sizeInfo);
    }

    private void OnTreeCheckStateChanged()
    {
        if (_activeOperation == ActiveOperationKind.None)
        {
            ScheduleExistingShaCountRefresh();
        }
    }

    private void CancelExistingShaCountScan()
    {
        _shaCountGeneration++;
        _shaCountCts?.Cancel();
        _shaCountCts?.Dispose();
        _shaCountCts = null;
    }

    /// <summary>
    /// Collects checked folders and individual files currently loaded in the TreeView without
    /// triggering lazy expansion.
    /// </summary>
    /// <returns>A tuple of directories to scan recursively and individual file parent directories to check.</returns>
    private (List<string> RecursiveDirs, List<string> SingleDirs) CollectCheckedCountTargets()
    {
        List<string> recursiveDirs = [];
        List<string> singleDirs = [];
        if (SelectedItemsTreeView.ItemsSource is not ObservableCollection<FileSystemItem> roots)
        {
            return (recursiveDirs, singleDirs);
        }

        Stack<FileSystemItem> stack = new(roots);
        while (stack.Count > 0)
        {
            FileSystemItem item = stack.Pop();
            if (item.IsDirectory)
            {
                if (item.IsChecked == true)
                {
                    recursiveDirs.Add(item.FullPath);
                }
                else if (item.IsChecked == null && !item.HasDummyChild)
                {
                    foreach (FileSystemItem child in item.Children)
                    {
                        stack.Push(child);
                    }
                }
            }
            else if (item.IsChecked == true)
            {
                string? parentDir = Path.GetDirectoryName(item.FullPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    singleDirs.Add(parentDir);
                }
            }
        }

        return (recursiveDirs, singleDirs);
    }

    /// <summary>
    /// Formats the <see cref="ExistingShaFilesMenuItem"/> submenu header for a known count of existing
    /// <c>.sha256</c> manifest files.
    /// </summary>
    /// <param name="count">The number of <c>.sha256</c> files discovered in the current selection.</param>
    /// <returns>A concise menu header distinguishing manifest files from individual file entries.</returns>
    private static string FormatExistingShaActionsHeader(int count) => count switch
    {
        0 => "_Existing .SHA256 Files (none found)",
        1 => "_Existing .SHA256 Files (1 found)",
        _ => $"_Existing .SHA256 Files ({count:N0} found)"
    };

    /// <summary>
    /// Updates <see cref="ExistingShaFilesMenuItem"/> on the UI thread during an active Create/Update run
    /// using the pre-run baseline count (when known) plus newly created <c>.sha256</c> manifests.
    /// </summary>
    /// <param name="baselineCount">The pre-run existing manifest count, or <see langword="null"/> if the initial count had not completed.</param>
    /// <param name="newlyCreatedCount">Number of brand-new <c>.sha256</c> files written so far during this run.</param>
    private void UpdateLiveExistingShaHeader(int? baselineCount, int newlyCreatedCount)
    {
        if (baselineCount.HasValue)
        {
            int liveTotal = baselineCount.Value + newlyCreatedCount;
            _lastExistingShaCount = liveTotal;
            ExistingShaFilesMenuItem.Header = FormatExistingShaActionsHeader(liveTotal);
        }
        else if (newlyCreatedCount > 0)
        {
            ExistingShaFilesMenuItem.Header = $"_Existing .SHA256 Files (+{newlyCreatedCount:N0} created)";
        }
    }

    /// <summary>
    /// Schedules a debounced, lazy background scan counting existing ShaUtils <c>.sha256</c> files
    /// and scanned directories in the current selection, updating <see cref="ExistingShaFilesMenuItem"/>
    /// at most every 500 ms.
    /// </summary>
    private async void ScheduleExistingShaCountRefresh()
    {
        CancelExistingShaCountScan();
        int generation = _shaCountGeneration;
        _lastExistingShaCount = null;

        var (recursiveDirs, singleDirs) = CollectCheckedCountTargets();
        if (recursiveDirs.Count == 0 && singleDirs.Count == 0)
        {
            ExistingShaFilesMenuItem.Header = "_Existing .SHA256 Files (none selected)";
            return;
        }

        ExistingShaFilesMenuItem.Header = "_Existing .SHA256 Files (counting...)";
        var cts = new CancellationTokenSource();
        _shaCountCts = cts;
        CancellationToken token = cts.Token;

        IProgress<(int ShaCount, int ScannedDirs)> progress = new Progress<(int ShaCount, int ScannedDirs)>(update =>
        {
            if (generation == _shaCountGeneration)
            {
                string dirUnit = update.ScannedDirs == 1 ? "dir" : "dirs";
                ExistingShaFilesMenuItem.Header =
                    $"_Existing .SHA256 Files (counting: {update.ShaCount:N0} found, {update.ScannedDirs:N0} {dirUnit}...)";
            }
        });

        try
        {
            // Short debounce avoids kicking off unnecessary disk walks while clicking multiple checkboxes rapidly.
            await Task.Delay(250, token);

            int finalCount = await Task.Run(() => CountExistingSha256Files(recursiveDirs, singleDirs, progress, token), token);
            if (generation == _shaCountGeneration)
            {
                _lastExistingShaCount = finalCount;
                ExistingShaFilesMenuItem.Header = FormatExistingShaActionsHeader(finalCount);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection change, drive switch, or started operation.
        }
        catch
        {
            if (generation == _shaCountGeneration)
            {
                ExistingShaFilesMenuItem.Header = "_Existing .SHA256 Files";
            }
        }
    }

    /// <summary>
    /// Counts existing ShaUtils <c>.sha256</c> manifest files across the selected directories,
    /// reporting live <c>(ShaCount, ScannedDirs)</c> progress at most every 500 ms.
    /// </summary>
    /// <param name="recursiveDirs">Directories to traverse recursively using a single-pass enumeration.</param>
    /// <param name="singleDirs">Parent directories of individually checked files to probe directly.</param>
    /// <param name="progress">Progress sink receiving throttled counts of matched manifest files and scanned directories.</param>
    /// <param name="token">Cancellation token used to abort the scan when the selection changes or an operation starts.</param>
    /// <returns>The total number of matching <c>.sha256</c> manifest files discovered.</returns>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="token"/> is canceled during traversal.</exception>
    private static int CountExistingSha256Files(
        List<string> recursiveDirs,
        List<string> singleDirs,
        IProgress<(int ShaCount, int ScannedDirs)> progress,
        CancellationToken token)
    {
        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int shaCount = 0;
        int scannedDirs = 0;
        long lastReportTicks = Stopwatch.GetTimestamp();

        // Throttle UI updates across both folder boundaries and huge flat directory enumerations.
        void TryReportProgress()
        {
            long now = Stopwatch.GetTimestamp();
            if (now - lastReportTicks >= ShaCountUpdateIntervalTicks)
            {
                lastReportTicks = now;
                progress.Report((shaCount, scannedDirs));
            }
        }

        // Drive roots store ".sha256"; subdirectories store "<FolderName>.sha256".
        static string GetExpectedShaFileName(string dirPath)
        {
            return Path.GetPathRoot(dirPath) == dirPath
                ? ".sha256"
                : Path.GetFileName(dirPath) + ".sha256";
        }

        // 1. Check parent folders of individually checked files via direct existence probe.
        foreach (string dir in singleDirs)
        {
            token.ThrowIfCancellationRequested();
            if (!visitedDirs.Add(dir))
            {
                continue;
            }

            scannedDirs++;
            try
            {
                if (File.Exists(Path.Combine(dir, GetExpectedShaFileName(dir))))
                {
                    shaCount++;
                }
            }
            catch
            {
                // Ignore inaccessible paths.
            }

            TryReportProgress();
        }

        // 2. Recursively walk checked folders with a single OS pass per directory for both manifest lookup and subfolder discovery.
        var enumerationOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            // Must include Hidden and System files because ShaUtils creates hidden .sha256 files by default.
            AttributesToSkip = FileAttributes.None,
            ReturnSpecialDirectories = false
        };

        var queue = new Queue<string>();
        foreach (string dir in recursiveDirs)
        {
            if (visitedDirs.Add(dir))
            {
                queue.Enqueue(dir);
            }
        }

        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string currentDir = queue.Dequeue();
            scannedDirs++;

            string shaFileName = GetExpectedShaFileName(currentDir);
            bool foundShaInCurrentDir = false;

            try
            {
                // Return only non-reparse subdirectories (applying OS-aware folder exclusions) to avoid allocating strings for skipped files.
                var dirEntries = new FileSystemEnumerable<string>(
                    currentDir,
                    static (ref entry) => entry.ToFullPath(),
                    enumerationOptions)
                {
                    ShouldIncludePredicate = (ref entry) =>
                    {
                        token.ThrowIfCancellationRequested();

                        if (!entry.IsDirectory)
                        {
                            if (!foundShaInCurrentDir && entry.FileName.Equals(shaFileName, StringComparison.OrdinalIgnoreCase))
                            {
                                foundShaInCurrentDir = true;
                                shaCount++;
                            }

                            TryReportProgress();
                            return false;
                        }

                        // Skip symlinks and junctions directly from directory entry metadata to avoid extra GetAttributes calls.
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            TryReportProgress();
                            return false;
                        }

                        if (ShouldExcludeDirectory(currentDir, entry.FileName))
                        {
                            TryReportProgress();
                            return false;
                        }

                        return true;
                    }
                };

                foreach (string subDir in dirEntries)
                {
                    if (visitedDirs.Add(subDir))
                    {
                        queue.Enqueue(subDir);
                    }

                    TryReportProgress();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip unreadable folders without aborting the count.
            }

            TryReportProgress();
        }

        return shaCount;
    }

    /// <summary>
    /// Probes readiness, storage metadata, and saved benchmark settings off the UI thread for
    /// <paramref name="selectedDrive"/>, updates the thread count menu, and populates the directory tree.
    /// </summary>
    /// <param name="selectedDrive">The drive selected from <c>Drive [...] -&gt; Select Drive</c>.</param>
    private async Task LoadSelectedDriveAsync(DriveInfo selectedDrive)
    {
        DismissRightClickNotice();
        CancelExistingShaCountScan();
        _lastExistingShaCount = null;
        ExistingShaFilesMenuItem.Header = "_Existing .SHA256 Files (none selected)";

        bool isReady = await Task.Run(() =>
        {
            try
            {
                return selectedDrive.IsReady;
            }
            catch
            {
                return false;
            }
        });

        if (!isReady)
        {
            BenchmarkDriveMenuItem.IsEnabled = false;
            LogMessage($"Drive '{selectedDrive.Name}' is not ready or not accessible.");
            SelectedItemsTreeView.ItemsSource = null;
            return;
        }

        BenchmarkDriveMenuItem.IsEnabled = true;
        await ApplyDriveThreadProfileAsync(selectedDrive);

        SelectedItemsTreeView.ItemsSource = null;
        await RefreshTreeView(selectedDrive.Name);
    }

    private static int GetSystemMaxThreads()
    {
        return Math.Max(1, Environment.ProcessorCount - 2);
    }

    /// <summary>
    /// Populates <see cref="ThreadCountMenuItem"/> with an Auto reset action followed by
    /// every valid thread count from <c>1</c> through <see cref="GetSystemMaxThreads"/>.
    /// </summary>
    private void InitializeThreadCountMenu()
    {
        int maxThreads = GetSystemMaxThreads();
        ThreadCountMenuItem.Items.Clear();

        var autoItem = new MenuItem
        {
            Header = "_Auto (Reset to Benchmarked / Default)"
        };
        autoItem.Click += ThreadCountAuto_Click;
        ThreadCountMenuItem.Items.Add(autoItem);
        ThreadCountMenuItem.Items.Add(new Separator());

        for (int i = 1; i <= maxThreads; i++)
        {
            var countItem = new MenuItem
            {
                Header = i == 1 ? "1 Thread" : $"{i} Threads",
                Tag = i
            };
            countItem.Click += ThreadCountOption_Click;
            ThreadCountMenuItem.Items.Add(countItem);
        }

        SetSelectedThreadCount(maxThreads);
    }

    /// <summary>
    /// Updates the active thread count, submenu header label, and checkmark state across <see cref="ThreadCountMenuItem"/>.
    /// </summary>
    /// <param name="threadCount">Desired concurrency level; clamped to <c>[1, GetSystemMaxThreads()]</c>.</param>
    private void SetSelectedThreadCount(int threadCount)
    {
        _selectedThreadCount = Math.Clamp(threadCount, 1, GetSystemMaxThreads());
        ThreadCountMenuItem.Header = $"_Thread Count [{_selectedThreadCount}]";

        foreach (object entry in ThreadCountMenuItem.Items)
        {
            if (entry is MenuItem { Tag: int count } item)
            {
                item.IsChecked = count == _selectedThreadCount;
            }
        }
    }

    /// <summary>
    /// Resets the active thread count to the selected drive's saved benchmark result or OS-informed default.
    /// </summary>
    /// <param name="sender">The <c>Auto</c> menu item.</param>
    /// <param name="e">Routed click event arguments.</param>
    private async void ThreadCountAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_activeOperation != ActiveOperationKind.None)
        {
            return;
        }

        if (_selectedDriveItem?.Drive is not { IsReady: true } drive)
        {
            LogMessage("Please select a ready drive before resetting thread count.");
            return;
        }

        await ApplyDriveThreadProfileAsync(drive);
    }

    /// <summary>
    /// Captures the result and metadata produced by <see cref="RunDriveBenchmarkWithDialog"/>.
    /// </summary>
    /// <param name="Result">Completed benchmark result, or <see langword="null"/> when skipped, canceled, or failed.</param>
    /// <param name="StorageInfo">Detected storage metadata for the benchmarked drive.</param>
    /// <param name="WasCanceled"><see langword="true"/> when the user canceled the benchmark dialog.</param>
    /// <param name="Error">Unexpected exception raised during benchmarking, if any.</param>
    private sealed record DriveBenchmarkRunOutcome(
        DriveBenchmarkResult? Result,
        DriveStorageInfo StorageInfo,
        bool WasCanceled,
        Exception? Error);

    /// <summary>
    /// Handles manual selection of a thread count from <see cref="ThreadCountMenuItem"/>: runs a full
    /// read-only benchmark (including the requested count) inside <see cref="BenchmarkProgressDialog"/>,
    /// refreshes the saved optimum, and prompts the user when the chosen count is at least 3% slower.
    /// </summary>
    /// <param name="sender">The clicked numeric thread menu item carrying an <see cref="int"/> tag.</param>
    /// <param name="e">Routed click event arguments.</param>
    private void ThreadCountOption_Click(object sender, RoutedEventArgs e)
    {
        if (_activeOperation != ActiveOperationKind.None || sender is not MenuItem { Tag: int requestedCount })
        {
            return;
        }

        if (requestedCount == _selectedThreadCount)
        {
            return;
        }

        string chosenUnit = requestedCount == 1 ? "thread" : "threads";
        if (_selectedDriveItem is not { Drive.IsReady: true } selected)
        {
            SetSelectedThreadCount(requestedCount);
            LogMessage($"Thread count manually set to {requestedCount} {chosenUnit}.");
            return;
        }

        int previousThreadCount = GetSelectedThreadCountClamped();
        string previousUnit = previousThreadCount == 1 ? "thread" : "threads";
        string driveLabel = selected.Drive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 1. Run a fresh full benchmark so stale saved optima cannot mislead the comparison.
        DriveBenchmarkRunOutcome outcome = RunDriveBenchmarkWithDialog(selected.Drive, requiredThreadCount: requestedCount);
        if (outcome.WasCanceled)
        {
            SetSelectedThreadCount(previousThreadCount);
            LogMessage($"Thread count change canceled. Kept {previousThreadCount} {previousUnit}.");
            return;
        }

        if (outcome.Error != null)
        {
            SetSelectedThreadCount(previousThreadCount);
            LogMessage($"Error benchmarking {driveLabel}: {outcome.Error.Message}. Kept {previousThreadCount} {previousUnit}.");
            return;
        }

        if (outcome.Result == null)
        {
            SetSelectedThreadCount(requestedCount);
            LogMessage($"Benchmark skipped for {driveLabel}: no readable non-empty files were found. Applying {requestedCount} {chosenUnit}.");
            return;
        }

        // 2. Persist and log the refreshed benchmark result before evaluating the requested count.
        DriveBenchmarkResult result = outcome.Result;
        DriveBenchmark.SaveBenchmarkResult(selected.Drive.Name, outcome.StorageInfo, result);

        double peakMbPerSec = result.PeakBytesPerSecond / (1024.0 * 1024.0);
        string cacheNote = result.UsedCacheBypass ? "uncached" : "buffered fallback";
        int optimumThreads = result.RecommendedThreads;
        string optimumUnit = optimumThreads == 1 ? "thread" : "threads";
        LogMessage(
            $"Benchmark complete for {driveLabel}: Optimal = {optimumThreads} {optimumUnit} ({peakMbPerSec:F1} MB/s peak, {cacheNote}, {result.StopReason}). Saved for this volume.",
            "LogSuccessBrush",
            bold: true);

        BenchmarkStepResult? optimumStep = result.Steps.FirstOrDefault(s => s.Threads == optimumThreads);
        BenchmarkStepResult? chosenStep = result.Steps.FirstOrDefault(s => s.Threads == requestedCount);

        if (requestedCount == optimumThreads)
        {
            SetSelectedThreadCount(requestedCount);
            double optSpeed = optimumStep != null ? optimumStep.BytesPerSecond / (1024.0 * 1024.0) : peakMbPerSec;
            LogMessage($"Thread count set to {requestedCount} {chosenUnit} (matches measured optimum at {optSpeed:N1} MB/s).");
            return;
        }

        if (optimumStep == null || chosenStep == null || optimumStep.BytesPerSecond <= 0)
        {
            SetSelectedThreadCount(requestedCount);
            LogMessage($"Thread count manually set to {requestedCount} {chosenUnit}.");
            return;
        }

        // 3. Warn only when the chosen count is at least 3% slower than optimum to avoid normal run-to-run jitter.
        double chosenMbPerSec = chosenStep.BytesPerSecond / (1024.0 * 1024.0);
        double optimumMbPerSec = optimumStep.BytesPerSecond / (1024.0 * 1024.0);
        double percentSlower = (optimumStep.BytesPerSecond - chosenStep.BytesPerSecond) / optimumStep.BytesPerSecond * 100.0;

        if (percentSlower < 3.0)
        {
            SetSelectedThreadCount(requestedCount);
            double signedDeltaPct = (chosenStep.BytesPerSecond - optimumStep.BytesPerSecond) / optimumStep.BytesPerSecond * 100.0;
            LogMessage($"Thread count set to {requestedCount} {chosenUnit} ({chosenMbPerSec:N1} MB/s vs. optimum {optimumThreads} {optimumUnit} at {optimumMbPerSec:N1} MB/s, {signedDeltaPct:+0.0;-0.0;0.0}%).");
            return;
        }

        string chosenTitleUnit = requestedCount == 1 ? "Thread" : "Threads";
        string optimumTitleUnit = optimumThreads == 1 ? "Thread" : "Threads";
        string message =
            $"You chose {requestedCount} {chosenUnit} ({chosenMbPerSec:N1} MB/s), which benchmarking shows is {percentSlower:F1}% slower than the optimum of {optimumThreads} {optimumUnit} ({optimumMbPerSec:N1} MB/s).\n\n" +
            $"Are you sure you want to use {requestedCount} {chosenUnit}?";

        // Collapse Cancel when reverting to the previous count would be identical to switching to the optimum.
        IReadOnlyList<ThemedDialogButton> buttons = previousThreadCount == optimumThreads
            ? [
                new ThemedDialogButton($"Yes, Use {requestedCount} {chosenTitleUnit}", MessageBoxResult.Yes),
                new ThemedDialogButton($"Use Optimum ({optimumThreads} {optimumTitleUnit})", MessageBoxResult.No, IsDefault: true, IsCancel: true)
              ]
            : [
                new ThemedDialogButton($"Yes, Use {requestedCount} {chosenTitleUnit}", MessageBoxResult.Yes),
                new ThemedDialogButton($"Use Optimum ({optimumThreads} {optimumTitleUnit})", MessageBoxResult.No, IsDefault: true),
                new ThemedDialogButton("Cancel", MessageBoxResult.Cancel, IsCancel: true)
              ];

        MessageBoxResult choice = ThemedMessageBox.ShowCustom(
            this,
            message,
            "Confirm Thread Count",
            buttons,
            MessageBoxImage.Warning);

        if (choice == MessageBoxResult.Yes)
        {
            SetSelectedThreadCount(requestedCount);
            LogMessage($"Thread count manually set to {requestedCount} {chosenUnit} ({chosenMbPerSec:N1} MB/s, {percentSlower:F1}% slower than optimum {optimumThreads} {optimumUnit} at {optimumMbPerSec:N1} MB/s).");
        }
        else if (choice == MessageBoxResult.No)
        {
            SetSelectedThreadCount(optimumThreads);
            LogMessage($"Thread count set to optimum: {optimumThreads} {optimumUnit} ({optimumMbPerSec:N1} MB/s).");
        }
        else
        {
            SetSelectedThreadCount(previousThreadCount);
            LogMessage($"Thread count change canceled. Restored previous thread count ({previousThreadCount} {previousUnit}).");
        }
    }

    private int GetSelectedThreadCountClamped()
    {
        return Math.Clamp(_selectedThreadCount, 1, GetSystemMaxThreads());
    }

    /// <summary>
    /// Detects the selected drive's storage media type via Windows storage metadata off the UI thread
    /// and sets <see cref="ThreadCountMenuItem"/> to either the previously saved benchmark result or the
    /// OS-informed default thread count.
    /// </summary>
    /// <param name="selectedDrive">The ready drive currently selected by the user.</param>
    private async Task ApplyDriveThreadProfileAsync(DriveInfo selectedDrive)
    {
        int systemMax = GetSystemMaxThreads();
        var (storageInfo, saved) = await Task.Run(() =>
        {
            DriveStorageInfo info = DriveBenchmark.DetectDriveStorage(selectedDrive, systemMax);
            DriveBenchmark.TryGetSavedBenchmark(selectedDrive.Name, out SavedDriveBenchmark? savedRecord);
            return (info, savedRecord);
        });

        string driveLabel = selectedDrive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (saved != null)
        {
            int restoredThreads = Math.Clamp(saved.RecommendedThreads, 1, systemMax);
            SetSelectedThreadCount(restoredThreads);
            double savedMbPerSec = saved.PeakBytesPerSecond / (1024.0 * 1024.0);
            LogMessageBold($"{driveLabel} [{storageInfo.Description}] — restored benchmarked thread count: {restoredThreads} ({savedMbPerSec:F1} MB/s).");
            return;
        }

        SetSelectedThreadCount(storageInfo.SuggestedThreads);
        string threadWord = storageInfo.SuggestedThreads == 1 ? "thread" : "threads";
        LogMessageBold($"{driveLabel} [{storageInfo.Description}] detected. Default set to {storageInfo.SuggestedThreads} {threadWord} (system max={systemMax}). Use Drive -> Benchmark Selected Drive to measure optimal concurrency.");
    }

    /// <summary>
    /// Runs a read-only drive benchmark inside the modal <see cref="BenchmarkProgressDialog"/> while keeping
    /// the main window's benchmark UI state, logging, and cancellation lifecycle synchronized.
    /// </summary>
    /// <param name="selectedDrive">Ready drive to benchmark.</param>
    /// <param name="requiredThreadCount">Optional thread count guaranteed to be measured even if skipped by the sweep.</param>
    /// <returns>The structured outcome of the benchmark run.</returns>
    private DriveBenchmarkRunOutcome RunDriveBenchmarkWithDialog(DriveInfo selectedDrive, int? requiredThreadCount = null)
    {
        int systemMax = GetSystemMaxThreads();
        DriveStorageInfo storageInfo = DriveBenchmark.DetectDriveStorage(selectedDrive, systemMax);
        List<string> preferredRoots = CollectCheckedLoadedDirectories(selectedDrive.Name);
        string driveLabel = selectedDrive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        _activeOperation = ActiveOperationKind.Benchmark;
        _cancellationTokenSource = new CancellationTokenSource();
        SetUiForBenchmarkState(true);

        var stopwatch = Stopwatch.StartNew();
        IProgress<string> logProgress = new Progress<string>(msg => LogMessage(msg));

        try
        {
            LogMessageBold($"Starting read-only benchmark on {driveLabel} [{storageInfo.Description}] (max {systemMax} threads)...");
            var dialog = new BenchmarkProgressDialog(
                driveLabel,
                storageInfo.Description,
                _cancellationTokenSource,
                (phaseProgress, token) => DriveBenchmark.RunBenchmarkAsync(
                    selectedDrive.Name,
                    systemMax,
                    preferredRoots,
                    BenchmarkExcludedFolderNames,
                    BenchmarkExcludedFileNames,
                    logProgress,
                    token,
                    requiredThreadCount,
                    phaseProgress))
            {
                Owner = this
            };

            dialog.ShowDialog();
            return new DriveBenchmarkRunOutcome(dialog.Result, storageInfo, dialog.WasCanceled, dialog.Error);
        }
        finally
        {
            stopwatch.Stop();
            LogMessage($"Benchmark elapsed time: {FormatElapsed(stopwatch.Elapsed)}");
            _activeOperation = ActiveOperationKind.None;
            SetUiForBenchmarkState(false);
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = null;
        }
    }

    /// <summary>
    /// Runs a read-only, cache-bypassing multi-file SHA-256 thread-scaling benchmark for the selected drive,
    /// displaying <see cref="BenchmarkProgressDialog"/> while streaming per-step speeds to the status log
    /// and saving the optimal thread count for future sessions.
    /// </summary>
    private void BenchmarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDriveItem is not { Drive.IsReady: true } selected)
        {
            LogMessage("Please select a ready drive before running the benchmark.");
            return;
        }

        int previousThreadCount = GetSelectedThreadCountClamped();
        string driveLabel = selected.Drive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        DriveBenchmarkRunOutcome outcome = RunDriveBenchmarkWithDialog(selected.Drive);

        if (outcome.WasCanceled)
        {
            SetSelectedThreadCount(previousThreadCount);
            LogMessage($"Benchmark canceled by the user. Restored previous thread count ({previousThreadCount}).");
            return;
        }

        if (outcome.Error != null)
        {
            SetSelectedThreadCount(previousThreadCount);
            LogMessage($"Error during benchmark on {driveLabel}: {outcome.Error.Message}");
            return;
        }

        if (outcome.Result == null)
        {
            LogMessage($"Benchmark skipped for {driveLabel}: no readable non-empty files were found on the drive.");
            return;
        }

        DriveBenchmarkResult result = outcome.Result;
        DriveBenchmark.SaveBenchmarkResult(selected.Drive.Name, outcome.StorageInfo, result);
        SetSelectedThreadCount(result.RecommendedThreads);

        double peakMbPerSec = result.PeakBytesPerSecond / (1024.0 * 1024.0);
        string cacheNote = result.UsedCacheBypass ? "uncached" : "buffered fallback";
        string threadWord = result.RecommendedThreads == 1 ? "thread" : "threads";
        LogMessage(
            $"Benchmark complete for {driveLabel}: Optimal = {result.RecommendedThreads} {threadWord} ({peakMbPerSec:F1} MB/s peak, {cacheNote}, {result.StopReason}). Saved for this volume.",
            "LogSuccessBrush",
            bold: true);
    }

    /// <summary>
    /// Collects checked directory paths currently loaded in the TreeView on <paramref name="driveRoot"/>
    /// without triggering lazy directory expansion.
    /// </summary>
    /// <param name="driveRoot">Target drive root used to filter returned paths.</param>
    /// <returns>List of checked directory paths to prefer during benchmark file sampling.</returns>
    private List<string> CollectCheckedLoadedDirectories(string driveRoot)
    {
        List<string> results = [];
        if (SelectedItemsTreeView.ItemsSource is not ObservableCollection<FileSystemItem> roots)
        {
            return results;
        }

        Stack<FileSystemItem> stack = new(roots);
        while (stack.Count > 0)
        {
            FileSystemItem item = stack.Pop();
            if (!item.IsDirectory)
            {
                continue;
            }

            if (item.IsChecked == true &&
                item.FullPath.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.FullPath, driveRoot, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(item.FullPath);
            }

            // Never trigger lazy disk loading just to gather benchmark hints.
            if (!item.HasDummyChild && (item.IsChecked == true || item.IsChecked == null))
            {
                foreach (FileSystemItem child in item.Children)
                {
                    if (child.IsDirectory)
                    {
                        stack.Push(child);
                    }
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Toggles UI controls for an in-progress benchmark while keeping the TreeView visible
    /// so the user can monitor live per-step results in the status log.
    /// </summary>
    /// <param name="isRunning"><see langword="true"/> when a benchmark starts; <see langword="false"/> when it completes or is canceled.</param>
    private void SetUiForBenchmarkState(bool isRunning)
    {
        if (isRunning)
        {
            CancelExistingShaCountScan();
        }

        bool enableControls = !isRunning;
        SelectDriveMenuItem.IsEnabled = enableControls;
        RefreshDrivesMenuItem.IsEnabled = enableControls;
        ThreadCountMenuItem.IsEnabled = enableControls;
        BenchmarkDriveMenuItem.IsEnabled = enableControls;
        BenchmarkDriveMenuItem.Header = isRunning ? "Benchmarking..." : "_Benchmark Selected Drive";
        CreateMenuItem.IsEnabled = enableControls;
        SkipExistingShaMenuItem.IsEnabled = enableControls;
        SkipLargeFilesMenuItem.IsEnabled = enableControls;
        VerifyMenuItem.IsEnabled = enableControls;
        CompareFoldersMenuItem.IsEnabled = enableControls;
        CountEntriesMenuItem.IsEnabled = enableControls;
        HideNewShaFilesMenuItem.IsEnabled = enableControls;
        ExistingShaFilesMenuItem.IsEnabled = enableControls;

        UpdateCancelControls("Cancel _Operation", isRunning);

        Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
    }

    private void LogMessageBold(string message)
    {
        Dispatcher.Invoke(() =>
        {
            var item = new ListBoxItem
            {
                Content = $"{DateTime.Now:HH:mm:ss}: {message}",
                FontWeight = FontWeights.Bold
            };
            StatusLogListBox.Items.Add(item);
            StatusLogListBox.ScrollIntoView(item);
        });
    }

    /// <summary>
    /// Rebuilds the worker slot list to match the active thread count for the current phase.
    /// Passing <c>0</c> clears the list during pre-hashing discovery and filter phases.
    /// </summary>
    /// <param name="workerCount">Number of active worker slots to display.</param>
    private void InitializeWorkerSlots(int workerCount)
    {
        _workerSlots.Clear();
        for (int i = 0; i < workerCount; i++)
        {
            _workerSlots.Add(new WorkerSlot { SlotId = i });
        }
    }

    private void SetUiForOperationState(bool isRunning, int workerCount = 0)
    {
        if (isRunning)
        {
            DismissRightClickNotice();
            CancelExistingShaCountScan();
            SelectDriveMenuItem.IsEnabled = false;
            RefreshDrivesMenuItem.IsEnabled = false;
            ThreadCountMenuItem.IsEnabled = false;
            BenchmarkDriveMenuItem.IsEnabled = false;
            _totalFilesProcessed = 0;
            InitializeWorkerSlots(workerCount);
            OverallProgressBar.IsIndeterminate = false;
            OverallProgressBar.Maximum = 1;
            OverallProgressBar.Value = 0;
            OverallProgressText.Text = "Preparing...";
            SelectedItemsTreeView.Visibility = Visibility.Collapsed;
            ProgressViewGrid.Visibility = Visibility.Visible;
            CreateMenuItem.IsEnabled = false;
            SkipExistingShaMenuItem.IsEnabled = false;
            SkipLargeFilesMenuItem.IsEnabled = false;
            VerifyMenuItem.IsEnabled = false;
            CompareFoldersMenuItem.IsEnabled = false;
            CountEntriesMenuItem.IsEnabled = false;
            HideNewShaFilesMenuItem.IsEnabled = false;
            ExistingShaFilesMenuItem.IsEnabled = false;
            UpdateCancelControls("Cancel _Operation", true);
        }
        else
        {
            SelectDriveMenuItem.IsEnabled = true;
            RefreshDrivesMenuItem.IsEnabled = true;
            ThreadCountMenuItem.IsEnabled = true;
            BenchmarkDriveMenuItem.IsEnabled = _selectedDriveItem is { Drive.IsReady: true };
            OverallProgressBar.IsIndeterminate = false;
            ProgressViewGrid.Visibility = Visibility.Collapsed;
            SelectedItemsTreeView.Visibility = Visibility.Visible;
            CreateMenuItem.IsEnabled = true;
            SkipExistingShaMenuItem.IsEnabled = true;
            SkipLargeFilesMenuItem.IsEnabled = true;
            VerifyMenuItem.IsEnabled = true;
            CompareFoldersMenuItem.IsEnabled = true;
            CountEntriesMenuItem.IsEnabled = true;
            HideNewShaFilesMenuItem.IsEnabled = true;
            ExistingShaFilesMenuItem.IsEnabled = true;
            UpdateCancelControls("Cancel _Operation", false);
        }
        Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
    }

    /// <summary>
    /// Prompts for explicit confirmation before running <paramref name="operationDescription"/> across the
    /// entire active booted Windows drive root, while leaving individual folders and non-OS drives unaffected.
    /// </summary>
    /// <param name="operationDescription">Human-readable description of the operation being started.</param>
    /// <returns><see langword="true"/> to proceed; <see langword="false"/> if the user declined.</returns>
    private bool ConfirmLiveSystemDriveOperation(string operationDescription)
    {
        var rootItems = SelectedItemsTreeView.ItemsSource as ObservableCollection<FileSystemItem>;
        if (rootItems is not { Count: 1 } ||
            rootItems[0].IsChecked != true ||
            !IsSystemDriveRoot(rootItems[0].FullPath))
        {
            return true;
        }

        string driveRoot = rootItems[0].FullPath;
        string message =
            $"You have selected the entire live Windows system drive ({driveRoot}) for:\n" +
            $"  {operationDescription}\n\n" +
            "Core Windows folders (Windows, Program Files, ProgramData, Users\\*\\AppData), kernel-locked files, " +
            "and cloud-only placeholders are skipped automatically. However, scanning the rest of an active OS " +
            $"drive can still encounter locked user files, cloud-synced folders, or permission errors (for example, writing {driveRoot}.sha256 without Administrator rights).\n\n" +
            "For most users, selecting specific folders (such as Users\\<you>\\Documents) is safer and faster.\n\n" +
            "Do you want to continue anyway?";

        MessageBoxResult choice = ThemedMessageBox.Show(
            this,
            message,
            "Confirm Live Windows Drive Selection",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (choice != MessageBoxResult.Yes)
        {
            LogMessage($"{operationDescription} canceled by user (live OS drive confirmation).");
            return false;
        }

        return true;
    }

    private async void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmLiveSystemDriveOperation("Create/Update .SHA256 files"))
        {
            return;
        }

        _activeOperation = ActiveOperationKind.CreateUpdate;
        _cancellationState = CancellationState.NotCancelled;
        _saveProgressOnCancel = true;
        _activeWorkerCount = 0;
        _pauseGate = new ManualResetEventSlim(true);
        _cancellationTokenSource = new CancellationTokenSource();
        _forceCancellationTokenSource = new CancellationTokenSource();
        var gracefulToken = _cancellationTokenSource.Token;
        var forceToken = _forceCancellationTokenSource.Token;
        var stopwatch = new Stopwatch();
        var hashingStopwatch = new Stopwatch();
        long totalBytesHashed = 0;
        int totalFilesToProcess = 0;
        long totalBytesToProcess = 0;
        long overallBytesProcessed = 0;
        var hashingErrorDetails = new ConcurrentBag<string>();
        int? baselineShaCount = _lastExistingShaCount;
        CancelExistingShaCountScan();
        bool makeHidden = HideNewShaFilesMenuItem.IsChecked;
        bool skipExistingEntries = SkipExistingShaMenuItem.IsChecked;
        bool skipLargeFiles = SkipLargeFilesMenuItem.IsChecked;
        IProgress<ProgressReport> progress = new Progress<ProgressReport>(report =>
        {
            switch (report.Type)
            {
                case ProgressReport.ReportType.OverallFileCompleted:
                    UpdateOverallProgress(
                        report.OverallProgress,
                        totalFilesToProcess,
                        "files hashed",
                        report.OverallBytesProcessed,
                        totalBytesToProcess,
                        showByteProgress: true);
                    if (_activeCreateTracker != null)
                    {
                        UpdateLiveExistingShaHeader(baselineShaCount, _activeCreateTracker.CreatedNewManifestCount);
                    }
                    break;

                case ProgressReport.ReportType.SlotUpdate:
                    if (report.SlotIndex < _workerSlots.Count)
                    {
                        var slot = _workerSlots[report.SlotIndex];
                        switch (report.UpdateType)
                        {
                            case ProgressReport.SlotUpdateType.Started:
                                slot.FileName = report.FileName;
                                slot.FileSize = report.FileSize;
                                slot.ShowProgressBar = report.FullFileSize > LargeFileThreshold;
                                slot.ProgressPercentage = 0;
                                slot.StatusText = "Starting...";
                                break;
                            case ProgressReport.SlotUpdateType.InProgress:
                                slot.ProgressPercentage = report.ProgressPercentage;
                                slot.StatusText = report.StatusText;
                                break;
                            case ProgressReport.SlotUpdateType.Finished:
                                slot.Clear();
                                break;
                        }
                    }
                    break;
                case ProgressReport.ReportType.StatusMessage:
                    LogMessage(report.Message);
                    break;
            }
        });
        int workerThreads = GetSelectedThreadCountClamped();
        try
        {
            stopwatch.Start();
            _isPreHashingPhase = true;
            SetUiForOperationState(true, 0);
            SetIndeterminateOverallProgress("Collecting files...");
            LogMessage("Collecting files for Create/Update operation...");

            // 1. Collect checked files while showing live indeterminate discovery progress.
            var rootItems = SelectedItemsTreeView.ItemsSource as ObservableCollection<FileSystemItem> ?? [];
            var checkedItemsList = new List<FileSystemItem>();
            IsProgrammaticallyUpdatingTree = true;
            try
            {
                await foreach (var item in GetCheckedItems(
                    rootItems,
                    gracefulToken,
                    (dirs, files) => SetIndeterminateOverallProgress($"Collecting files... ({dirs:N0} dirs, {files:N0} files found)")))
                {
                    checkedItemsList.Add(item);
                }
            }
            finally
            {
                IsProgrammaticallyUpdatingTree = false;
            }
            gracefulToken.ThrowIfCancellationRequested();

            var checkedFiles = checkedItemsList
                .Where(item => IsEligibleCheckedFile(item, skipLargeFiles))
                .ToList();
            if (checkedFiles.Count == 0)
            {
                LogMessage("No eligible files selected for Create/Update operation.");
                return;
            }

            // 2. Optionally filter out files that already have an entry in their folder's .sha256 manifest (parallelized by directory).
            List<FileSystemItem> filesToHash = checkedFiles;
            if (skipExistingEntries)
            {
                var dirGroups = checkedFiles
                    .GroupBy(f => Path.GetDirectoryName(f.FullPath) ?? Path.GetPathRoot(f.FullPath)!, StringComparer.OrdinalIgnoreCase)
                    .Select(g => (DirPath: g.Key, Files: g.ToList()))
                    .ToList();
                int totalDirs = dirGroups.Count;
                int filterThreads = GetSelectedThreadCountClamped();

                LogMessage($"Checking existing .sha256 entries across {checkedFiles.Count:N0} selected file(s) in {totalDirs:N0} director{(totalDirs == 1 ? "y" : "ies")}...");
                UpdateDirectoryCheckProgress(0, totalDirs, $"Checking .sha256 files: 0 / {totalDirs:N0} directories (0 skipped, 0 to hash)");

                var remainingByGroup = new List<FileSystemItem>?[totalDirs];
                int checkedDirs = 0;
                int skippedExistingCount = 0;
                int remainingFileCount = 0;
                long lastFilterReportTicks = 0;
                IProgress<(int CheckedDirs, int Skipped, int Remaining)> filterProgress =
                    new Progress<(int CheckedDirs, int Skipped, int Remaining)>(u =>
                        UpdateDirectoryCheckProgress(
                            u.CheckedDirs,
                            totalDirs,
                            $"Checking .sha256 files: {u.CheckedDirs:N0} / {totalDirs:N0} directories ({u.Skipped:N0} skipped, {u.Remaining:N0} to hash)"));

                filesToHash = await Task.Run(() =>
                {
                    Parallel.For(
                        0,
                        totalDirs,
                        new ParallelOptions { MaxDegreeOfParallelism = filterThreads, CancellationToken = gracefulToken },
                        groupIndex =>
                        {
                            var (dirPath, groupFiles) = dirGroups[groupIndex];
                            string shaFileName = Path.GetPathRoot(dirPath) == dirPath ? ".sha256" : Path.GetFileName(dirPath) + ".sha256";
                            string shaFilePath = Path.Combine(dirPath, shaFileName);
                            Dictionary<string, Sha256Entry> existingEntries = ReadSha256File(shaFilePath);

                            int localSkipped = 0;
                            List<FileSystemItem>? localRemaining = null;
                            foreach (FileSystemItem fileItem in groupFiles)
                            {
                                if (existingEntries.ContainsKey(fileItem.Name))
                                {
                                    localSkipped++;
                                }
                                else
                                {
                                    localRemaining ??= [];
                                    localRemaining.Add(fileItem);
                                }
                            }

                            remainingByGroup[groupIndex] = localRemaining;
                            int totalSkipped = localSkipped > 0
                                ? Interlocked.Add(ref skippedExistingCount, localSkipped)
                                : Volatile.Read(ref skippedExistingCount);
                            int localRemainingCount = localRemaining?.Count ?? 0;
                            int totalRemaining = localRemainingCount > 0
                                ? Interlocked.Add(ref remainingFileCount, localRemainingCount)
                                : Volatile.Read(ref remainingFileCount);
                            int dirsDone = Interlocked.Increment(ref checkedDirs);

                            if (dirsDone == totalDirs || TryConsumeThrottleWindow(ref lastFilterReportTicks, OverallByteProgressThrottleTicks))
                            {
                                filterProgress.Report((dirsDone, totalSkipped, totalRemaining));
                            }
                        });

                    List<FileSystemItem> remaining = new(Volatile.Read(ref remainingFileCount));
                    foreach (List<FileSystemItem>? groupRemaining in remainingByGroup)
                    {
                        if (groupRemaining != null)
                        {
                            remaining.AddRange(groupRemaining);
                        }
                    }

                    return remaining;
                }, gracefulToken);

                LogMessage($"Resume filter: skipped {skippedExistingCount:N0} file(s) already in .sha256; {filesToHash.Count:N0} file(s) remaining to hash.");
                if (filesToHash.Count == 0)
                {
                    LogMessage("All selected files already have .sha256 entries. Nothing to do.");
                    return;
                }
            }

            // 3. Transition into active multi-threaded hashing.
            _activeCreateTracker = new CreateRunTracker(filesToHash.Select(f => f.FullPath), makeHidden);

            _isPreHashingPhase = false;
            InitializeWorkerSlots(workerThreads);

            totalFilesToProcess = filesToHash.Count;
            totalBytesToProcess = filesToHash.Sum(f => f.FileSize);

            UpdateOverallProgress(0, totalFilesToProcess, "files hashed", 0, totalBytesToProcess, showByteProgress: true);
            LogMessage($"Found {totalFilesToProcess:N0} files ({FormatFileSize(totalBytesToProcess)}) to process. Using {workerThreads} worker threads.");
            var fileQueue = new ConcurrentQueue<FileSystemItem>(filesToHash);

            var consumerTasks = new List<Task>();
            long lastOverallReportTicks = 0;
            hashingStopwatch.Start();
            for (int i = 0; i < workerThreads; i++)
            {
                int slotIndex = i;
                var slotProgress = new SlotProgressForwarder(slotIndex, progress);
                consumerTasks.Add(Task.Run(async () =>
                {
                    long lastSlotReportTicks = 0;
                    try
                    {
                        while (true)
                        {
                            // Wait here while the Cancel dialog is open so no new files start before the user decides.
                            _pauseGate.Wait(gracefulToken);
                            gracefulToken.ThrowIfCancellationRequested();

                            if (!fileQueue.TryDequeue(out var fileItem))
                            {
                                break;
                            }

                            Interlocked.Increment(ref _activeWorkerCount);
                            long fileSize = fileItem.FileSize;
                            long fileReportedBytes = 0;

                            // Throttle small-file slot updates so fast NVMe/SSD drives do not flood the WPF Dispatcher.
                            long nowTicks = Stopwatch.GetTimestamp();
                            if (fileSize > LargeFileThreshold || nowTicks - lastSlotReportTicks >= UiProgressThrottleTicks)
                            {
                                lastSlotReportTicks = nowTicks;
                                progress.Report(new ProgressReport
                                {
                                    Type = ProgressReport.ReportType.SlotUpdate,
                                    UpdateType = ProgressReport.SlotUpdateType.Started,
                                    SlotIndex = slotIndex,
                                    FileName = fileItem.Name,
                                    FileSize = FormatFileSize(fileSize),
                                    FullFileSize = fileSize
                                });
                            }

                            try
                            {
                                string hash = await CalculateSha256(
                                    fileItem.FullPath,
                                    forceToken,
                                    slotProgress,
                                    delta =>
                                    {
                                        fileReportedBytes += delta;
                                        long liveBytes = Interlocked.Add(ref overallBytesProcessed, delta);
                                        if (TryConsumeThrottleWindow(ref lastOverallReportTicks, OverallByteProgressThrottleTicks))
                                        {
                                            progress.Report(new ProgressReport
                                            {
                                                Type = ProgressReport.ReportType.OverallFileCompleted,
                                                OverallProgress = Volatile.Read(ref _totalFilesProcessed),
                                                OverallBytesProcessed = liveBytes
                                            });
                                        }
                                    });
                                _activeCreateTracker.RecordFileHashed(fileItem.FullPath, hash, hashingErrorDetails);
                                Interlocked.Add(ref totalBytesHashed, fileSize);
                            }
                            catch (Exception fileEx) when (fileEx is not OperationCanceledException)
                            {
                                _activeCreateTracker.RecordFileFailed(fileItem.FullPath, hashingErrorDetails);
                                hashingErrorDetails.Add($"{fileItem.FullPath}: {fileEx.Message}");
                            }
                            finally
                            {
                                // Reconcile any difference between planned size and bytes read so completed/failed files reach 100% cleanly.
                                if (!forceToken.IsCancellationRequested)
                                {
                                    long deltaAdjust = fileSize - fileReportedBytes;
                                    if (deltaAdjust != 0)
                                    {
                                        Interlocked.Add(ref overallBytesProcessed, deltaAdjust);
                                    }
                                }

                                Interlocked.Decrement(ref _activeWorkerCount);
                                int currentProgress = Interlocked.Increment(ref _totalFilesProcessed);
                                if (currentProgress == totalFilesToProcess || TryConsumeThrottleWindow(ref lastOverallReportTicks, OverallByteProgressThrottleTicks))
                                {
                                    progress.Report(new ProgressReport
                                    {
                                        Type = ProgressReport.ReportType.OverallFileCompleted,
                                        OverallProgress = currentProgress,
                                        OverallBytesProcessed = Interlocked.Read(ref overallBytesProcessed)
                                    });
                                }
                            }
                        }
                    }
                    finally
                    {
                        // Always clear the slot to Idle even when exiting via graceful or forced cancellation.
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.SlotUpdate, UpdateType = ProgressReport.SlotUpdateType.Finished, SlotIndex = slotIndex });
                    }
                }, gracefulToken));
            }
            await Task.WhenAll(consumerTasks);
            hashingStopwatch.Stop();

            if (_cancellationState != CancellationState.NotCancelled && !_saveProgressOnCancel)
            {
                var (deletedCount, restoredCount) = _activeCreateTracker.RevertAllFlushedDirectories(hashingErrorDetails);
                LogMessage($"Operation canceled. Discarded progress from this run ({deletedCount} new .sha256 file(s) deleted, {restoredCount} existing .sha256 file(s) restored).");
            }
            else
            {
                int flushedFolders = _activeCreateTracker.FlushAllPendingDirectories(hashingErrorDetails);
                UpdateLiveExistingShaHeader(baselineShaCount, _activeCreateTracker.CreatedNewManifestCount);
                LogMessage($"Create/Update operation complete. Files processed: {_totalFilesProcessed}, folders saved: {flushedFolders}.");
            }

            ReportErrors("Processing", hashingErrorDetails);
            if (_selectedDriveItem is { } selectedDriveItem)
            {
                await RefreshTreeView(selectedDriveItem.Drive.Name);
            }
        }
        catch (OperationCanceledException)
        {
            if (_activeCreateTracker != null)
            {
                if (!_saveProgressOnCancel)
                {
                    var (deletedCount, restoredCount) = _activeCreateTracker.RevertAllFlushedDirectories(hashingErrorDetails);
                    LogMessage($"Operation canceled. Discarded progress from this run ({deletedCount} new .sha256 file(s) deleted, {restoredCount} existing .sha256 file(s) restored).");
                }
                else
                {
                    int flushedFolders = _activeCreateTracker.FlushAllPendingDirectories(hashingErrorDetails);
                    LogMessage($"Operation canceled. Saved completed hashes across {flushedFolders} folder(s).");
                }
            }
            else
            {
                LogMessage("Operation was canceled by the user.");
            }

            LogMessage($"Summary: {_totalFilesProcessed} files were processed before cancellation.");
            ReportErrors("Processing", hashingErrorDetails);
        }
        catch (Exception ex)
        {
            LogMessage($"Error during Create/Update operation: {ex.Message}");
        }
        finally
        {
            hashingStopwatch.Stop();
            stopwatch.Stop();
            if (totalBytesHashed > 0)
            {
                LogMessageBold(FormatThroughputSummary(totalBytesHashed, hashingStopwatch.Elapsed, workerThreads));
            }
            LogMessage($"Total elapsed time: {FormatElapsed(stopwatch.Elapsed)}");
            bool shouldRefreshShaCount = _activeCreateTracker != null || !baselineShaCount.HasValue;
            SetUiForOperationState(false);
            _cancellationState = CancellationState.NotCancelled;
            _activeOperation = ActiveOperationKind.None;
            _isPreHashingPhase = false;
            _activeCreateTracker = null;
            _activeWorkerCount = 0;
            _saveProgressOnCancel = true;
            _pauseGate?.Dispose();
            _pauseGate = null;
            _cancellationTokenSource?.Dispose();
            _forceCancellationTokenSource?.Dispose();
            if (shouldRefreshShaCount)
            {
                ScheduleExistingShaCountRefresh();
            }
        }
    }


    private async void VerifyButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmLiveSystemDriveOperation("Verify .SHA256 files"))
        {
            return;
        }

        _activeOperation = ActiveOperationKind.Verify;
        _cancellationState = CancellationState.NotCancelled;
        _activeWorkerCount = 0;
        _pauseGate = new ManualResetEventSlim(true);
        _cancellationTokenSource = new CancellationTokenSource();
        _forceCancellationTokenSource = new CancellationTokenSource();
        var gracefulToken = _cancellationTokenSource.Token;
        var forceToken = _forceCancellationTokenSource.Token;
        var stopwatch = new Stopwatch();

        int totalFilesToProcess = 0;
        long totalBytesToProcess = 0;
        long overallBytesProcessed = 0;
        bool skipLargeFiles = SkipLargeFilesMenuItem.IsChecked;

        IProgress<ProgressReport> progress = new Progress<ProgressReport>(report =>
        {
            switch (report.Type)
            {
                case ProgressReport.ReportType.OverallFileCompleted:
                    UpdateOverallProgress(
                        report.OverallProgress,
                        totalFilesToProcess,
                        "files verified",
                        report.OverallBytesProcessed,
                        totalBytesToProcess,
                        showByteProgress: true);
                    break;

                case ProgressReport.ReportType.SlotUpdate:
                    if (report.SlotIndex < _workerSlots.Count)
                    {
                        var slot = _workerSlots[report.SlotIndex];
                        switch (report.UpdateType)
                        {
                            case ProgressReport.SlotUpdateType.Started:
                                slot.FileName = report.FileName;
                                slot.FileSize = report.FileSize;
                                slot.ShowProgressBar = report.FullFileSize > LargeFileThreshold;
                                slot.ProgressPercentage = 0;
                                slot.StatusText = "Verifying...";
                                break;
                            case ProgressReport.SlotUpdateType.InProgress:
                                slot.ProgressPercentage = report.ProgressPercentage;
                                slot.StatusText = report.StatusText;
                                break;
                            case ProgressReport.SlotUpdateType.Finished:
                                slot.Clear();
                                break;
                        }
                    }
                    break;
            }
        });

        int totalMatches = 0;
        var hashingStopwatch = new Stopwatch();
        long totalBytesHashed = 0;
        bool throughputLogged = false;
        var mismatchDetails = new ConcurrentBag<string>();
        var readErrorDetails = new ConcurrentBag<string>();
        var withoutShaEntryDetails = new ConcurrentBag<string>();
        var missingOnDiskDetails = new ConcurrentBag<string>();
        int workerThreads = GetSelectedThreadCountClamped();
        try
        {
            stopwatch.Start();
            _isPreHashingPhase = true;
            SetUiForOperationState(true, 0);
            SetIndeterminateOverallProgress("Collecting files...");
            LogMessage("Collecting files for Verify operation...");

            ObservableCollection<FileSystemItem> rootItems = SelectedItemsTreeView.ItemsSource as ObservableCollection<FileSystemItem> ?? [];
            var checkedItemsList = new List<FileSystemItem>();
            IsProgrammaticallyUpdatingTree = true;
            try
            {
                await foreach (var item in GetCheckedItems(
                    rootItems,
                    gracefulToken,
                    (dirs, files) => SetIndeterminateOverallProgress($"Collecting files... ({dirs:N0} dirs, {files:N0} files found)")))
                {
                    checkedItemsList.Add(item);
                }
            }
            finally
            {
                IsProgrammaticallyUpdatingTree = false;
            }
            gracefulToken.ThrowIfCancellationRequested();

            bool isFullDriveVerification = rootItems.Count == 1 && rootItems[0].IsChecked == true;

            List<FileSystemItem> checkedFiles = [];
            List<string> inaccessibleFolders = [];
            int skippedExcludedDirCount = 0;
            int skippedCloudFileCount = 0;
            int skippedLockedOsFileCount = 0;
            int skippedLargeFileCount = 0;

            foreach (FileSystemItem item in checkedItemsList)
            {
                if (item.IsDirectory)
                {
                    skippedExcludedDirCount += item.SkippedExcludedDirCount;
                    skippedCloudFileCount += item.SkippedCloudFileCount;
                    skippedLockedOsFileCount += item.SkippedLockedOsFileCount;
                    if (item.IsAccessDenied)
                    {
                        inaccessibleFolders.Add(item.FullPath);
                    }
                }
                else if (IsEligibleCheckedFile(item, skipLargeFiles: false))
                {
                    if (skipLargeFiles && LargeFileExtensions.Contains(Path.GetExtension(item.Name)))
                    {
                        skippedLargeFileCount++;
                    }
                    else
                    {
                        checkedFiles.Add(item);
                    }
                }
            }

            var skipSummary = new VerifySkipSummary(
                skippedExcludedDirCount,
                skippedLockedOsFileCount,
                skippedCloudFileCount,
                skippedLargeFileCount);

            if (checkedFiles.Count == 0 && inaccessibleFolders.Count == 0)
            {
                LogMessage(skipSummary.HasAny
                    ? $"No eligible files selected for Verify operation (skipped: {skipSummary.FormatSummary()})."
                    : "No eligible files selected for Verify operation.");
                return;
            }

            if (checkedFiles.Count > 0)
            {
                _isPreHashingPhase = false;
                InitializeWorkerSlots(workerThreads);

                totalFilesToProcess = checkedFiles.Count;
                totalBytesToProcess = checkedFiles.Sum(f => f.FileSize);

                UpdateOverallProgress(0, totalFilesToProcess, "files verified", 0, totalBytesToProcess, showByteProgress: true);
                LogMessage($"Found {totalFilesToProcess:N0} selected files ({FormatFileSize(totalBytesToProcess)}) to check. Using {workerThreads} worker threads.");
                var fileQueue = new ConcurrentQueue<FileSystemItem>(checkedFiles);

                var consumerTasks = new List<Task>();
                long lastOverallReportTicks = 0;
                hashingStopwatch.Start();
                for (int i = 0; i < workerThreads; i++)
                {
                    int slotIndex = i;
                    var slotProgress = new SlotProgressForwarder(slotIndex, progress);
                    consumerTasks.Add(Task.Run(async () =>
                    {
                        var shaFileCache = new Dictionary<string, Dictionary<string, Sha256Entry>>(StringComparer.OrdinalIgnoreCase);
                        long lastSlotReportTicks = 0;

                        try
                        {
                            while (true)
                            {
                                _pauseGate.Wait(gracefulToken);
                                gracefulToken.ThrowIfCancellationRequested();

                                if (!fileQueue.TryDequeue(out var fileItem))
                                {
                                    break;
                                }

                                Interlocked.Increment(ref _activeWorkerCount);
                                long fileSize = fileItem.FileSize;
                                long fileReportedBytes = 0;

                                // Throttle small-file slot updates so fast NVMe/SSD drives do not flood the WPF Dispatcher.
                                long nowTicks = Stopwatch.GetTimestamp();
                                if (fileSize > LargeFileThreshold || nowTicks - lastSlotReportTicks >= UiProgressThrottleTicks)
                                {
                                    lastSlotReportTicks = nowTicks;
                                    progress.Report(new ProgressReport
                                    {
                                        Type = ProgressReport.ReportType.SlotUpdate,
                                        UpdateType = ProgressReport.SlotUpdateType.Started,
                                        SlotIndex = slotIndex,
                                        FileName = fileItem.Name,
                                        FileSize = FormatFileSize(fileSize),
                                        FullFileSize = fileSize
                                    });
                                }

                                try
                                {
                                    string directoryOrRootPath = Path.GetDirectoryName(fileItem.FullPath) ?? Path.GetPathRoot(fileItem.FullPath)!;
                                    if (!shaFileCache.TryGetValue(directoryOrRootPath, out Dictionary<string, Sha256Entry>? existingShaEntries))
                                    {
                                        string sha256FileName = Path.GetPathRoot(directoryOrRootPath) == directoryOrRootPath ? ".sha256" : Path.GetFileName(directoryOrRootPath) + ".sha256";
                                        string sha256FilePath = Path.Combine(directoryOrRootPath, sha256FileName);
                                        existingShaEntries = ReadSha256File(sha256FilePath);
                                        shaFileCache[directoryOrRootPath] = existingShaEntries;
                                    }

                                    if (existingShaEntries.TryGetValue(fileItem.Name, out Sha256Entry? storedEntry))
                                    {
                                        if (File.Exists(fileItem.FullPath))
                                        {
                                            string currentHash = await CalculateSha256(
                                                fileItem.FullPath,
                                                forceToken,
                                                slotProgress,
                                                delta =>
                                                {
                                                    fileReportedBytes += delta;
                                                    long liveBytes = Interlocked.Add(ref overallBytesProcessed, delta);
                                                    if (TryConsumeThrottleWindow(ref lastOverallReportTicks, OverallByteProgressThrottleTicks))
                                                    {
                                                        progress.Report(new ProgressReport
                                                        {
                                                            Type = ProgressReport.ReportType.OverallFileCompleted,
                                                            OverallProgress = Volatile.Read(ref _totalFilesProcessed),
                                                            OverallBytesProcessed = liveBytes
                                                        });
                                                    }
                                                });
                                            Interlocked.Add(ref totalBytesHashed, fileSize);
                                            if (string.Equals(currentHash, storedEntry.Hash, StringComparison.OrdinalIgnoreCase))
                                            {
                                                Interlocked.Increment(ref totalMatches);
                                            }
                                            else
                                            {
                                                mismatchDetails.Add(fileItem.FullPath);
                                            }
                                        }
                                        else
                                        {
                                            missingOnDiskDetails.Add(fileItem.FullPath);
                                        }
                                    }
                                    else
                                    {
                                        withoutShaEntryDetails.Add(fileItem.FullPath);
                                    }
                                }
                                catch (Exception fileEx) when (fileEx is not OperationCanceledException)
                                {
                                    // Track I/O and access errors separately so they do not inflate hash mismatches.
                                    readErrorDetails.Add($"{fileItem.FullPath}: {fileEx.Message}");
                                }
                                finally
                                {
                                    // Advance planned bytes for skipped/missing/failed files without skewing totalBytesHashed throughput stats.
                                    if (!forceToken.IsCancellationRequested)
                                    {
                                        long deltaAdjust = fileSize - fileReportedBytes;
                                        if (deltaAdjust != 0)
                                        {
                                            Interlocked.Add(ref overallBytesProcessed, deltaAdjust);
                                        }
                                    }

                                    Interlocked.Decrement(ref _activeWorkerCount);
                                    int currentProgress = Interlocked.Increment(ref _totalFilesProcessed);
                                    if (currentProgress == totalFilesToProcess || TryConsumeThrottleWindow(ref lastOverallReportTicks, OverallByteProgressThrottleTicks))
                                    {
                                        progress.Report(new ProgressReport
                                        {
                                            Type = ProgressReport.ReportType.OverallFileCompleted,
                                            OverallProgress = currentProgress,
                                            OverallBytesProcessed = Interlocked.Read(ref overallBytesProcessed)
                                        });
                                    }
                                }
                            }
                        }
                        finally
                        {
                            // Always clear the slot to Idle even when exiting via graceful or forced cancellation.
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.SlotUpdate, UpdateType = ProgressReport.SlotUpdateType.Finished, SlotIndex = slotIndex });
                        }
                    }, gracefulToken));
                }

                await Task.WhenAll(consumerTasks);
                hashingStopwatch.Stop();
            }

            int totalMismatches = mismatchDetails.Count;
            int totalReadErrors = readErrorDetails.Count;
            int totalWithoutShaEntry = withoutShaEntryDetails.Count;
            int totalMissingOnDisk = missingOnDiskDetails.Count;
            int totalInaccessibleFolders = inaccessibleFolders.Count;
            int totalIntegrityErrors = totalMismatches + totalReadErrors + totalMissingOnDisk + totalInaccessibleFolders;
            int totalCheckedAgainstSha = totalMatches + totalMismatches + totalReadErrors;

            string inaccessibleSuffix = totalInaccessibleFolders > 0
                ? $" | Inaccessible folders: {totalInaccessibleFolders:N0}"
                : string.Empty;
            string verifySummary =
                $"Verify complete. Selected: {_totalFilesProcessed:N0} | " +
                $"Checked against .sha256: {totalCheckedAgainstSha:N0} (Matched: {totalMatches:N0}, Hash mismatches: {totalMismatches:N0}, Read errors: {totalReadErrors:N0}) | " +
                $"Without .sha256 entry: {totalWithoutShaEntry:N0} | Missing on disk: {totalMissingOnDisk:N0}{inaccessibleSuffix}.";

            // Use a 3-tier outcome: green when all files match, amber when only uncovered files exist, red for integrity errors.
            if (totalIntegrityErrors == 0 && totalWithoutShaEntry == 0)
            {
                LogMessage(verifySummary, "LogSuccessBrush", bold: true);
            }
            else if (totalIntegrityErrors == 0)
            {
                LogMessage(verifySummary, "LogWarningBrush", bold: true);
            }
            else
            {
                LogMessage(verifySummary, "LogErrorBrush", bold: false);
            }

            if (skipSummary.HasAny)
            {
                LogMessage($"Skipped (excluded): {skipSummary.FormatSummary()}.");
            }

            ReportLogSamples("Hash Mismatches", "HASH MISMATCH", "hash mismatches", mismatchDetails);
            ReportLogSamples("Read Errors", "READ ERROR", "read errors", readErrorDetails);
            ReportLogSamples("Missing on Disk", "MISSING ON DISK", "missing-on-disk entries", missingOnDiskDetails);
            ReportLogSamples("Inaccessible Folders (permission denied)", "ACCESS DENIED", "inaccessible folders", inaccessibleFolders);
            ReportLogSamples("Files without a .sha256 entry (not hashed)", "NO .SHA256 ENTRY", "files without a .sha256 entry", withoutShaEntryDetails);

            if (totalBytesHashed > 0)
            {
                LogMessageBold(FormatThroughputSummary(totalBytesHashed, hashingStopwatch.Elapsed, workerThreads));
                throughputLogged = true;
            }

            if (totalIntegrityErrors == 0 && totalWithoutShaEntry == 0)
            {
                LogMessage("Successful verification. All files matched with no errors.");
            }
            else if (totalIntegrityErrors == 0)
            {
                LogMessage($"All {totalMatches:N0} covered file(s) matched with no hash errors ({totalWithoutShaEntry:N0} file(s) had no .sha256 entry and were not hashed).");
            }

            string? savedLogFilePath = null;
            if (isFullDriveVerification)
            {
                try
                {
                    string status = totalIntegrityErrors > 0
                        ? "ERRORS"
                        : totalWithoutShaEntry > 0
                            ? "WARNINGS"
                            : totalMatches == _totalFilesProcessed
                                ? "ALL GOOD"
                                : "ERRORS";
                    string dateString = DateTime.Now.ToString("yyyy-MM-dd");
                    string fileName = $"{dateString} - LastFullSHA256Verify - {status}.txt";

                    string driveRootPath = Path.GetPathRoot(rootItems.First().FullPath)!;
                    string filePath = Path.Combine(driveRootPath, fileName);

                    var logContent = new StringBuilder();
                    foreach (var item in StatusLogListBox.Items)
                    {
                        logContent.AppendLine(GetLogItemText(item));
                    }

                    File.WriteAllText(filePath, logContent.ToString());
                    savedLogFilePath = filePath;
                    LogMessage($"Full drive verification log saved to: {filePath}");
                }
                catch (Exception logEx)
                {
                    LogMessage($"Failed to save verification log file: {logEx.Message}");
                }
            }

            // Stop timing before presenting the modal summary so reading the dialog does not inflate elapsed time.
            stopwatch.Stop();
            var resultsDialog = new VerifyResultsDialog(
                _totalFilesProcessed,
                totalMatches,
                [.. mismatchDetails],
                [.. readErrorDetails],
                [.. withoutShaEntryDetails],
                [.. missingOnDiskDetails],
                inaccessibleFolders,
                skipSummary,
                totalBytesHashed,
                hashingStopwatch.Elapsed,
                stopwatch.Elapsed,
                workerThreads,
                savedLogFilePath,
                _lastSavedLogDirectory)
            {
                Owner = this
            };
            resultsDialog.ShowDialog();
            _lastSavedLogDirectory = resultsDialog.LastSavedDirectory ?? _lastSavedLogDirectory;
        }
        catch (OperationCanceledException)
        {
            if (_cancellationState == CancellationState.ForcedCancelRequested)
            {
                LogMessage("Operation was aborted by the user.");
            }
            else
            {
                LogMessage("Operation was canceled by the user.");
            }
            LogMessage(
                $"Summary before cancellation: {_totalFilesProcessed:N0} processed | " +
                $"Matched: {totalMatches:N0}, Hash mismatches: {mismatchDetails.Count:N0}, " +
                $"Read errors: {readErrorDetails.Count:N0}, Without .sha256 entry: {withoutShaEntryDetails.Count:N0}, " +
                $"Missing on disk: {missingOnDiskDetails.Count:N0}.");
        }
        catch (Exception ex)
        {
            LogMessage($"Error during Verify operation: {ex.Message}");
        }
        finally
        {
            hashingStopwatch.Stop();
            stopwatch.Stop();
            if (!throughputLogged && totalBytesHashed > 0)
            {
                LogMessageBold(FormatThroughputSummary(totalBytesHashed, hashingStopwatch.Elapsed, workerThreads));
            }
            LogMessage($"Total elapsed time: {FormatElapsed(stopwatch.Elapsed)}");
            SetUiForOperationState(false);
            _cancellationState = CancellationState.NotCancelled;
            _activeOperation = ActiveOperationKind.None;
            _isPreHashingPhase = false;
            _activeWorkerCount = 0;
            _pauseGate?.Dispose();
            _pauseGate = null;
            _cancellationTokenSource?.Dispose();
            _forceCancellationTokenSource?.Dispose();
        }
    }

    /// <summary>
    /// Handles Hide, Unhide, and Delete actions on existing <c>.sha256</c> manifest files
    /// triggered from the <c>Actions -&gt; Existing .SHA256 Files</c> submenu.
    /// </summary>
    /// <param name="sender">The clicked submenu item whose <see cref="FrameworkElement.Tag"/> encodes the action (<c>"1"</c>, <c>"2"</c>, or <c>"3"</c>).</param>
    /// <param name="e">Routed click event arguments.</param>
    private async void ExistingShaFileActionMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !int.TryParse(tag, out int selectedActionIndex))
        {
            return;
        }

        string actionText = selectedActionIndex switch
        {
            1 => "Make existing .SHA256 files HIDDEN",
            2 => "Make existing .SHA256 files VISIBLE",
            3 => "DELETE all existing .SHA256 files",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(actionText))
        {
            return;
        }

        if (!ConfirmLiveSystemDriveOperation(actionText))
        {
            return;
        }
        string countNote = _lastExistingShaCount.HasValue
            ? $" ({_lastExistingShaCount.Value:N0} .sha256 file(s) found)"
            : string.Empty;
        string deleteComforter = selectedActionIndex == 3
            ? "\n\nOnly .sha256 files will be deleted; no other files will be affected."
            : string.Empty;
        MessageBoxResult defaultButton = selectedActionIndex == 3
            ? MessageBoxResult.Cancel
            : MessageBoxResult.None;
        var result = ThemedMessageBox.Show(
            $"Are you sure you want to {actionText.ToLowerInvariant()}{countNote} for all selected directories?{deleteComforter}",
            "Confirm Action",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            defaultButton);
        if (result != MessageBoxResult.OK)
        {
            LogMessage("Action canceled by user.");
            return;
        }

        _activeOperation = ActiveOperationKind.ExistingShaActions;
        _cancellationTokenSource = new CancellationTokenSource();
        var token = _cancellationTokenSource.Token;
        var stopwatch = new Stopwatch();
        int filesAffected = 0;
        try
        {
            stopwatch.Start();
            SetUiForOperationState(true, 0);
            SetIndeterminateOverallProgress("Collecting directories...");
            LogMessage($"Collecting directories for: {actionText}...");

            var rootItems = SelectedItemsTreeView.ItemsSource as ObservableCollection<FileSystemItem> ?? [];
            var checkedItemsList = new List<FileSystemItem>();
            IsProgrammaticallyUpdatingTree = true;
            try
            {
                await foreach (var item in GetCheckedItems(
                    rootItems,
                    token,
                    (dirs, _) => SetIndeterminateOverallProgress($"Collecting directories... ({dirs:N0} dirs found)")))
                {
                    checkedItemsList.Add(item);
                }
            }
            finally
            {
                IsProgrammaticallyUpdatingTree = false;
            }
            token.ThrowIfCancellationRequested();
            List<string?> directoriesToProcess =
            [
                .. checkedItemsList
                    .Select(item => item.IsDirectory ? item.FullPath : Path.GetDirectoryName(item.FullPath))
                    .Where(dir => !string.IsNullOrEmpty(dir))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
            ];
            if (directoriesToProcess.Count == 0)
            {
                LogMessage("No eligible files or directories selected for this action.");
                return;
            }

            InitializeWorkerSlots(1);
            UpdateOverallProgress(0, directoriesToProcess.Count, "directories processed");
            LogMessage($"Found {directoriesToProcess.Count:N0} directories to check. Starting...");

            var errorDetails = new List<string>();
            long lastOverallReportTicks = 0;
            await Task.Run(() =>
            {
                for (int i = 0; i < directoriesToProcess.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var directoryPath = directoriesToProcess[i];

                    string sha256FileName = Path.GetPathRoot(directoryPath) == directoryPath ? ".sha256" : Path.GetFileName(directoryPath) + ".sha256";
                    string sha256FilePath = Path.Combine(directoryPath!, sha256FileName);

                    _workerSlots[0].FileName = sha256FileName;
                    _workerSlots[0].FileSize = "";

                    if (File.Exists(sha256FilePath))
                    {
                        try
                        {
                            switch (selectedActionIndex)
                            {
                                case 1: // Make HIDDEN
                                    File.SetAttributes(sha256FilePath, File.GetAttributes(sha256FilePath) | FileAttributes.Hidden);
                                    filesAffected++;
                                    break;
                                case 2: // Make VISIBLE
                                    File.SetAttributes(sha256FilePath, File.GetAttributes(sha256FilePath) & ~FileAttributes.Hidden);
                                    filesAffected++;
                                    break;
                                case 3: // DELETE
                                    File.SetAttributes(sha256FilePath, File.GetAttributes(sha256FilePath) & ~FileAttributes.ReadOnly & ~FileAttributes.Hidden);
                                    File.Delete(sha256FilePath);
                                    filesAffected++;
                                    break;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            errorDetails.Add($"{sha256FilePath}: {ex.Message}");
                        }
                    }
                    int currentProgress = i + 1;
                    if (currentProgress == directoriesToProcess.Count || TryConsumeThrottleWindow(ref lastOverallReportTicks))
                    {
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            UpdateOverallProgress(currentProgress, directoriesToProcess.Count, "directories processed");
                        });
                    }
                }
            }, token);
            LogMessage($"Action '{actionText}' complete. Total .SHA256 files affected: {filesAffected}.");
            ReportErrors("File Action", errorDetails);
            if (_selectedDriveItem != null)
            {
                await RefreshTreeView(_selectedDriveItem.Drive.Name);
            }
        }
        catch (OperationCanceledException)
        {
            LogMessage($"Action '{actionText}' was canceled by the user.");
            LogMessage($"Summary: {filesAffected} .sha256 files affected before cancellation.");
        }
        catch (Exception ex)
        {
            LogMessage($"Error during '{actionText}' operation: {ex.Message}");
        }
        finally
        {
            stopwatch.Stop();
            LogMessage($"Total elapsed time: {FormatElapsed(stopwatch.Elapsed)}");
            SetUiForOperationState(false);
            _activeOperation = ActiveOperationKind.None;
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = null;
            ScheduleExistingShaCountRefresh();
        }
    }

    /// <summary>
    /// Scans the selected directories and reports how many files have or lack entries in their folder's
    /// <c>.sha256</c> manifest, along with the number of checked folders with files, folders without files
    /// (empty or subfolder-only), and existing <c>.sha256</c> files, using the built-in progress bar,
    /// parallel manifest reads, and live cancellation.
    /// </summary>
    private async void CountEntriesButton_Click(object sender, RoutedEventArgs e)
    {
        _activeOperation = ActiveOperationKind.CountEntries;
        _cancellationTokenSource = new CancellationTokenSource();
        var token = _cancellationTokenSource.Token;
        var stopwatch = Stopwatch.StartNew();
        bool skipLargeFiles = SkipLargeFilesMenuItem.IsChecked;

        try
        {
            SetUiForOperationState(true, 0);
            SetIndeterminateOverallProgress("Collecting files...");
            LogMessage("Counting .sha256 entries for selected files...");

            // 1. Collect checked files with live indeterminate discovery progress.
            var rootItems = SelectedItemsTreeView.ItemsSource as ObservableCollection<FileSystemItem> ?? [];
            var checkedItemsList = new List<FileSystemItem>();
            IsProgrammaticallyUpdatingTree = true;
            try
            {
                await foreach (var item in GetCheckedItems(
                    rootItems,
                    token,
                    (dirs, files) => SetIndeterminateOverallProgress($"Collecting files... ({dirs:N0} dirs, {files:N0} files found)")))
                {
                    checkedItemsList.Add(item);
                }
            }
            finally
            {
                IsProgrammaticallyUpdatingTree = false;
            }
            token.ThrowIfCancellationRequested();

            var checkedFiles = checkedItemsList
                .Where(item => IsEligibleCheckedFile(item, skipLargeFiles))
                .ToList();
            if (checkedFiles.Count == 0)
            {
                LogMessage("No eligible files selected to count.");
                SetUiForOperationState(false);
                ThemedMessageBox.Show("No eligible files were selected.", "Count Entries", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 2. Group by directory and check manifests in parallel with determinate 250 ms progress updates.
            var dirGroups = checkedFiles
                .GroupBy(f => Path.GetDirectoryName(f.FullPath) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Where(g => !string.IsNullOrEmpty(g.Key))
                .Select(g => (DirPath: g.Key, Files: g.ToList()))
                .ToList();
            int totalDirs = dirGroups.Count;
            var dirsWithFiles = new HashSet<string>(dirGroups.Select(g => g.DirPath), StringComparer.OrdinalIgnoreCase);
            var checkedDirItems = checkedItemsList.Where(item => item.IsDirectory).ToList();
            int emptyDirCount = 0;
            int subfolderOnlyDirCount = 0;
            foreach (FileSystemItem dirItem in checkedDirItems)
            {
                if (dirsWithFiles.Contains(dirItem.FullPath))
                {
                    continue;
                }

                if (dirItem.Children.Any(c => c.IsDirectory))
                {
                    subfolderOnlyDirCount++;
                }
                else
                {
                    emptyDirCount++;
                }
            }

            int dirsWithoutFilesCount = emptyDirCount + subfolderOnlyDirCount;
            string? noFileFoldersLine = null;
            if (checkedDirItems.Count > 0)
            {
                noFileFoldersLine = dirsWithoutFilesCount == 0
                    ? "Folders without files: 0"
                    : emptyDirCount > 0 && subfolderOnlyDirCount > 0
                        ? $"Folders without files: {dirsWithoutFilesCount:N0} ({emptyDirCount:N0} empty, {subfolderOnlyDirCount:N0} containing only subfolders — no .sha256 files in these)"
                        : emptyDirCount > 0
                            ? $"Folders without files: {emptyDirCount:N0} (empty — no .sha256 files are created in empty folders)"
                            : $"Folders without files: {subfolderOnlyDirCount:N0} (subfolders only — no .sha256 files are created in folders without files)";
            }

            int workerThreads = GetSelectedThreadCountClamped();

            UpdateDirectoryCheckProgress(0, totalDirs, $"Checking .sha256 files: 0 / {totalDirs:N0} directories (0 with entry, 0 without)");

            int filesWithEntry = 0;
            int filesWithoutEntry = 0;
            int shaFilesChecked = 0;
            int checkedDirs = 0;
            long lastReportTicks = 0;
            IProgress<(int CheckedDirs, int WithEntry, int WithoutEntry)> countProgress =
                new Progress<(int CheckedDirs, int WithEntry, int WithoutEntry)>(u =>
                    UpdateDirectoryCheckProgress(
                        u.CheckedDirs,
                        totalDirs,
                        $"Checking .sha256 files: {u.CheckedDirs:N0} / {totalDirs:N0} directories ({u.WithEntry:N0} with entry, {u.WithoutEntry:N0} without)"));

            await Task.Run(() =>
            {
                Parallel.For(
                    0,
                    totalDirs,
                    new ParallelOptions { MaxDegreeOfParallelism = workerThreads, CancellationToken = token },
                    groupIndex =>
                    {
                        var (directoryPath, groupFiles) = dirGroups[groupIndex];
                        string sha256FileName = Path.GetPathRoot(directoryPath) == directoryPath
                            ? ".sha256"
                            : Path.GetFileName(directoryPath) + ".sha256";
                        string sha256FilePath = Path.Combine(directoryPath, sha256FileName);

                        int localWith = 0;
                        int localWithout = 0;
                        // Avoid allocating an empty dictionary and reading a nonexistent manifest.
                        if (File.Exists(sha256FilePath))
                        {
                            Interlocked.Increment(ref shaFilesChecked);
                            Dictionary<string, Sha256Entry> entries = ReadSha256File(sha256FilePath);
                            foreach (FileSystemItem fileItem in groupFiles)
                            {
                                if (entries.ContainsKey(fileItem.Name))
                                {
                                    localWith++;
                                }
                                else
                                {
                                    localWithout++;
                                }
                            }
                        }
                        else
                        {
                            localWithout = groupFiles.Count;
                        }

                        int totalWith = localWith > 0
                            ? Interlocked.Add(ref filesWithEntry, localWith)
                            : Volatile.Read(ref filesWithEntry);
                        int totalWithout = localWithout > 0
                            ? Interlocked.Add(ref filesWithoutEntry, localWithout)
                            : Volatile.Read(ref filesWithoutEntry);
                        int dirsDone = Interlocked.Increment(ref checkedDirs);

                        if (dirsDone == totalDirs || TryConsumeThrottleWindow(ref lastReportTicks, OverallByteProgressThrottleTicks))
                        {
                            countProgress.Report((dirsDone, totalWith, totalWithout));
                        }
                    });
            }, token);

            stopwatch.Stop();
            string fileUnit = checkedFiles.Count == 1 ? "file" : "files";
            string folderUnit = totalDirs == 1 ? "folder" : "folders";
            string shaFileUnit = shaFilesChecked == 1 ? ".sha256 file" : ".sha256 files";
            LogMessage($"Counting complete. Total files checked: {checkedFiles.Count:N0} across {totalDirs:N0} {folderUnit} with files ({shaFilesChecked:N0} {shaFileUnit} checked).");
            if (noFileFoldersLine != null)
            {
                LogMessage($"{noFileFoldersLine}.");
            }

            LogMessage($"Files WITH a .sha256 entry: {filesWithEntry:N0}");
            LogMessage($"Files WITHOUT a .sha256 entry: {filesWithoutEntry:N0}");

            // Restore the TreeView before displaying the summary dialog.
            SetUiForOperationState(false);

            string noFileFoldersDialogLine = noFileFoldersLine != null ? $"\n{noFileFoldersLine}." : string.Empty;
            string message = $"Counting complete for {checkedFiles.Count:N0} selected {fileUnit} across {totalDirs:N0} {folderUnit} with files ({shaFilesChecked:N0} {shaFileUnit} checked).{noFileFoldersDialogLine}\n\n" +
                             $"Files with a .sha256 entry: {filesWithEntry:N0}\n" +
                             $"Files without a .sha256 entry: {filesWithoutEntry:N0}\n\n" +
                             "IMPORTANT: This operation did NOT verify the hash values. It only checked for the presence of an entry in the corresponding .sha256 file.";
            ThemedMessageBox.Show(this, message, "Count .sha256 Entries Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            LogMessage("Count entries operation was canceled by the user.");
        }
        catch (Exception ex)
        {
            LogMessage($"Error while counting .sha256 entries: {ex.Message}");
        }
        finally
        {
            stopwatch.Stop();
            LogMessage($"Total elapsed time: {FormatElapsed(stopwatch.Elapsed)}");
            SetUiForOperationState(false);
            _activeOperation = ActiveOperationKind.None;
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = null;
        }
    }

    private async void CompareFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog1 = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the first directory that you wish to compare against or click cancel to cancel the entire compare operation"
        };

        if (!string.IsNullOrEmpty(_lastCompareFolder1))
        {
            dialog1.InitialDirectory = _lastCompareFolder1;
        }

        if (dialog1.ShowDialog() != true)
        {
            LogMessage("Folder comparison cancelled. First directory selection was cancelled.");
            return;
        }

        string firstFolder = dialog1.FolderName;
        _lastCompareFolder1 = firstFolder;

        var dialog2 = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the directory to compare to the previously chosen directory or click cancel to cancel the entire compare operation"
        };

        if (!string.IsNullOrEmpty(_lastCompareFolder2))
        {
            dialog2.InitialDirectory = _lastCompareFolder2;
        }
        else if (!string.IsNullOrEmpty(firstFolder))
        {
            try
            {
                string? parent = Path.GetDirectoryName(firstFolder);
                if (!string.IsNullOrEmpty(parent))
                {
                    dialog2.InitialDirectory = parent;
                }
            }
            catch { }
        }

        if (dialog2.ShowDialog() != true)
        {
            LogMessage("Folder comparison cancelled. Second directory selection was cancelled.");
            return;
        }

        string secondFolder = dialog2.FolderName;
        _lastCompareFolder2 = secondFolder;

        if (string.Equals(firstFolder, secondFolder, StringComparison.OrdinalIgnoreCase))
        {
            ThemedMessageBox.Show("Please choose two different folders to compare.", "Invalid Comparison", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var reviewDialog = new CompareFoldersDialog(firstFolder, secondFolder)
        {
            Owner = this
        };

        if (reviewDialog.ShowDialog() == true)
        {
            var type = reviewDialog.SelectedComparisonType;
            var action = reviewDialog.SelectedSha256Action;

            if (type is not ComparisonType.NamesSizesAndDates and not ComparisonType.Crc64 and not ComparisonType.Sha256)
            {
                ThemedMessageBox.Show("This comparison type is not yet implemented.", "Compare Folders", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _activeOperation = (type == ComparisonType.Sha256 && action is Sha256Action.GenerateOverwriteHidden or Sha256Action.GenerateOverwriteVisible)
                ? ActiveOperationKind.CompareFoldersWithShaWrite
                : ActiveOperationKind.CompareFolders;
            _cancellationState = CancellationState.NotCancelled;
            _saveProgressOnCancel = true;
            _activeWorkerCount = 0;
            _compareProcessedCount = 0;
            _pauseGate = new ManualResetEventSlim(true);
            _cancellationTokenSource = new CancellationTokenSource();
            _forceCancellationTokenSource = new CancellationTokenSource();
            Dictionary<string, FileComparisonMetadata>? capturedFilesA = null;
            Dictionary<string, FileComparisonMetadata>? capturedFilesB = null;
            var gracefulToken = _cancellationTokenSource.Token;
            var forceToken = _forceCancellationTokenSource.Token;
            var stopwatch = new Stopwatch();
            var hashingStopwatch = new Stopwatch();
            long totalBytesHashed = 0;
            bool throughputLogged = false;
            int compareTotalItems = 0;
            long compareTotalBytes = 0;
            string compareItemUnit = "files compared";
            bool compareShowBytes = false;

            int workerThreads = (type is ComparisonType.Crc64 or ComparisonType.Sha256) ? GetSelectedThreadCountClamped() : 0;
            SetUiForOperationState(true, workerThreads);

            IProgress<ProgressReport> progress = new Progress<ProgressReport>(report =>
            {
                switch (report.Type)
                {
                    case ProgressReport.ReportType.OverallFileCompleted:
                        UpdateOverallProgress(
                            report.OverallProgress,
                            compareTotalItems,
                            compareItemUnit,
                            report.OverallBytesProcessed,
                            compareTotalBytes,
                            compareShowBytes);
                        break;
                    case ProgressReport.ReportType.SlotUpdate:
                        if (report.SlotIndex < _workerSlots.Count)
                        {
                            var slot = _workerSlots[report.SlotIndex];
                            switch (report.UpdateType)
                            {
                                case ProgressReport.SlotUpdateType.Started:
                                    slot.FileName = report.FileName;
                                    slot.FileSize = report.FileSize;
                                    slot.ShowProgressBar = report.FullFileSize > LargeFileThreshold;
                                    slot.ProgressPercentage = 0;
                                    slot.StatusText = "Starting...";
                                    break;
                                case ProgressReport.SlotUpdateType.InProgress:
                                    slot.ProgressPercentage = report.ProgressPercentage;
                                    slot.StatusText = report.StatusText;
                                    break;
                                case ProgressReport.SlotUpdateType.Finished:
                                    slot.Clear();
                                    break;
                            }
                        }
                        break;
                    case ProgressReport.ReportType.StatusMessage:
                        LogMessage(report.Message, bold: report.IsBold);
                        break;
                }
            });

            try
            {
                stopwatch.Start();
                LogMessage("Starting folder comparison...");
                LogMessage($"Folder 1: {firstFolder}");
                LogMessage($"Folder 2: {secondFolder}");
                LogMessage($"Comparison Type: {type}");
                if (type == ComparisonType.Sha256)
                {
                    LogMessage($"SHA256 Option: {action}");
                }

                bool skipLargeFiles = false;
                Application.Current.Dispatcher.Invoke(() => skipLargeFiles = SkipLargeFilesMenuItem.IsChecked);

                await Task.Run(async () =>
                {
                    // 1. Scan Folder A
                    progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Scanning '{firstFolder}'..." });
                    var filesA = await ScanFolderAsync(firstFolder, skipLargeFiles, gracefulToken);
                    capturedFilesA = filesA;
                    progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Found {filesA.Count} files in '{firstFolder}'." });

                    // 2. Scan Folder B
                    progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Scanning '{secondFolder}'..." });
                    var filesB = await ScanFolderAsync(secondFolder, skipLargeFiles, gracefulToken);
                    capturedFilesB = filesB;
                    progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Found {filesB.Count} files in '{secondFolder}'." });

                    int matches = 0;
                    var onlyInA = new List<string>();
                    var onlyInB = new List<string>();

                    if (type == ComparisonType.NamesSizesAndDates)
                    {
                        var mismatches = new List<string>();

                        // Setup progress bar maximum
                        compareTotalItems = filesA.Count + filesB.Count;
                        compareTotalBytes = 0;
                        compareItemUnit = "files compared";
                        compareShowBytes = false;
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            UpdateOverallProgress(0, compareTotalItems, compareItemUnit);
                        });

                        int processedCount = 0;
                        long lastOverallReportTicks = 0;
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Comparing file names, sizes, and modification dates..." });

                        // Phase 1: Compare A to B
                        foreach (var kvp in filesA)
                        {
                            gracefulToken.ThrowIfCancellationRequested();
                            string relativePath = kvp.Key;
                            var metaA = kvp.Value;

                            if (filesB.TryGetValue(relativePath, out var metaB))
                            {
                                bool sizeMatch = metaA.Size == metaB.Size;
                                bool dateMatch = Math.Abs((metaA.LastWriteTimeUtc - metaB.LastWriteTimeUtc).TotalSeconds) <= 2;

                                if (sizeMatch && dateMatch)
                                {
                                    matches++;
                                }
                                else
                                {
                                    var reasons = new List<string>();
                                    if (!sizeMatch)
                                    {
                                        reasons.Add($"size differs ({FormatFileSize(metaA.Size)} vs {FormatFileSize(metaB.Size)})");
                                    }

                                    if (!dateMatch)
                                    {
                                        reasons.Add($"date differs ({metaA.LastWriteTimeUtc.ToLocalTime()} vs {metaB.LastWriteTimeUtc.ToLocalTime()})");
                                    }

                                    mismatches.Add($"{relativePath} ({string.Join(", ", reasons)})");
                                }
                            }
                            else
                            {
                                onlyInA.Add(relativePath);
                            }

                            processedCount++;
                            if (processedCount == compareTotalItems || TryConsumeThrottleWindow(ref lastOverallReportTicks))
                            {
                                progress.Report(new ProgressReport { Type = ProgressReport.ReportType.OverallFileCompleted, OverallProgress = processedCount });
                            }
                        }

                        // Phase 2: Check for files in B only
                        foreach (var kvp in filesB)
                        {
                            gracefulToken.ThrowIfCancellationRequested();
                            string relativePath = kvp.Key;

                            if (!filesA.ContainsKey(relativePath))
                            {
                                onlyInB.Add(relativePath);
                            }

                            processedCount++;
                            if (processedCount == compareTotalItems || TryConsumeThrottleWindow(ref lastOverallReportTicks))
                            {
                                progress.Report(new ProgressReport { Type = ProgressReport.ReportType.OverallFileCompleted, OverallProgress = processedCount });
                            }
                        }

                        // Logging results
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Folder comparison complete." });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Matches: {matches}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Mismatches (Size/Date): {mismatches.Count}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Only in Folder A: {onlyInA.Count}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Only in Folder B: {onlyInB.Count}" });

                        if (mismatches.Count == 0 && onlyInA.Count == 0 && onlyInB.Count == 0)
                        {
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Successful comparison. No errors." });
                        }

                        // Report detailed errors (up to 5 samples each)
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            ReportErrors("Mismatched (Size/Date)", mismatches);
                            ReportErrors("Only in Folder A", onlyInA);
                            ReportErrors("Only in Folder B", onlyInB);
                        });

                        // Show MessageBox summary on UI thread
                        string summaryMessage = $"Comparison complete for folders:\n" +
                                               $"1: {firstFolder}\n" +
                                               $"2: {secondFolder}\n\n" +
                                               $"Matches: {matches}\n" +
                                               $"Mismatches (Size/Date): {mismatches.Count}\n" +
                                               $"Only in Folder A: {onlyInA.Count}\n" +
                                               $"Only in Folder B: {onlyInB.Count}";
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            ThemedMessageBox.Show(this, summaryMessage, "Comparison Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                        });
                    }
                    else if (type == ComparisonType.Crc64)
                    {
                        var mismatchesCrc = new ConcurrentBag<string>();
                        var equalSizePairs = new List<(FileComparisonMetadata A, FileComparisonMetadata B)>();

                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Matching files and running size pre-checks..." });

                        // Phase 1: Match A to B and do size pre-checks
                        foreach (var kvp in filesA)
                        {
                            gracefulToken.ThrowIfCancellationRequested();
                            string relativePath = kvp.Key;
                            var metaA = kvp.Value;

                            if (filesB.TryGetValue(relativePath, out var metaB))
                            {
                                if (metaA.Size == metaB.Size)
                                {
                                    equalSizePairs.Add((metaA, metaB));
                                }
                                else
                                {
                                    mismatchesCrc.Add($"{relativePath} (size differs: {FormatFileSize(metaA.Size)} vs {FormatFileSize(metaB.Size)})");
                                }
                            }
                            else
                            {
                                onlyInA.Add(relativePath);
                            }
                        }

                        // Phase 2: Check for files in B only
                        foreach (var kvp in filesB)
                        {
                            gracefulToken.ThrowIfCancellationRequested();
                            string relativePath = kvp.Key;

                            if (!filesA.ContainsKey(relativePath))
                            {
                                onlyInB.Add(relativePath);
                            }
                        }

                        if (equalSizePairs.Count > 0)
                        {
                            compareTotalItems = equalSizePairs.Count;
                            compareTotalBytes = equalSizePairs.Sum(p => p.A.Size + p.B.Size);
                            compareItemUnit = "file pairs compared";
                            compareShowBytes = true;
                            long overallBytesProcessed = 0;

                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Calculating and comparing CRC64 checksums for {compareTotalItems:N0} files ({FormatFileSize(compareTotalBytes)}) using {workerThreads} worker threads..." });

                            Application.Current.Dispatcher.Invoke(() =>
                            {
                                UpdateOverallProgress(0, compareTotalItems, compareItemUnit, 0, compareTotalBytes, showByteProgress: true);
                            });

                            int processedCount = 0;
                            long lastOverallReportTicks = 0;
                            var pairQueue = new ConcurrentQueue<(FileComparisonMetadata A, FileComparisonMetadata B)>(equalSizePairs);
                            var consumerTasks = new List<Task>();
                            hashingStopwatch.Start();

                            for (int i = 0; i < workerThreads; i++)
                            {
                                int slotIndex = i;
                                consumerTasks.Add(Task.Run(async () =>
                                {
                                    long lastSlotReportTicks = 0;
                                    try
                                    {
                                        while (true)
                                        {
                                            _pauseGate.Wait(gracefulToken);
                                            gracefulToken.ThrowIfCancellationRequested();

                                            if (!pairQueue.TryDequeue(out var pair))
                                            {
                                                break;
                                            }

                                            Interlocked.Increment(ref _activeWorkerCount);
                                            var metaA = pair.A;
                                            var metaB = pair.B;
                                            long plannedBytes = metaA.Size + metaB.Size;
                                            long pairReportedBytes = 0;

                                            void ReportPairBytes(long delta)
                                            {
                                                pairReportedBytes += delta;
                                                long liveBytes = Interlocked.Add(ref overallBytesProcessed, delta);
                                                if (TryConsumeThrottleWindow(ref lastOverallReportTicks, OverallByteProgressThrottleTicks))
                                                {
                                                    progress.Report(new ProgressReport
                                                    {
                                                        Type = ProgressReport.ReportType.OverallFileCompleted,
                                                        OverallProgress = Volatile.Read(ref processedCount),
                                                        OverallBytesProcessed = liveBytes
                                                    });
                                                }
                                            }

                                            bool isLargeFile = metaA.Size > LargeFileThreshold;
                                            long nowTicks = Stopwatch.GetTimestamp();
                                            if (isLargeFile || nowTicks - lastSlotReportTicks >= UiProgressThrottleTicks)
                                            {
                                                lastSlotReportTicks = nowTicks;
                                                progress.Report(new ProgressReport
                                                {
                                                    Type = ProgressReport.ReportType.SlotUpdate,
                                                    UpdateType = ProgressReport.SlotUpdateType.Started,
                                                    SlotIndex = slotIndex,
                                                    FileName = metaA.RelativePath,
                                                    FileSize = FormatFileSize(metaA.Size),
                                                    FullFileSize = metaA.Size
                                                });
                                            }

                                            try
                                            {
                                                if (isLargeFile)
                                                {
                                                    progress.Report(new ProgressReport
                                                    {
                                                        Type = ProgressReport.ReportType.SlotUpdate,
                                                        UpdateType = ProgressReport.SlotUpdateType.InProgress,
                                                        SlotIndex = slotIndex,
                                                        ProgressPercentage = 0,
                                                        StatusText = "CRC64 A..."
                                                    });
                                                }
                                                ulong crcA = await Crc64.CalculateAsync(metaA.FullPath, forceToken, progress, slotIndex, ReportPairBytes);

                                                if (isLargeFile)
                                                {
                                                    progress.Report(new ProgressReport
                                                    {
                                                        Type = ProgressReport.ReportType.SlotUpdate,
                                                        UpdateType = ProgressReport.SlotUpdateType.InProgress,
                                                        SlotIndex = slotIndex,
                                                        ProgressPercentage = 0,
                                                        StatusText = "CRC64 B..."
                                                    });
                                                }
                                                ulong crcB = await Crc64.CalculateAsync(metaB.FullPath, forceToken, progress, slotIndex, ReportPairBytes);
                                                Interlocked.Add(ref totalBytesHashed, plannedBytes);

                                                if (crcA == crcB)
                                                {
                                                    Interlocked.Increment(ref matches);
                                                }
                                                else
                                                {
                                                    mismatchesCrc.Add($"{metaA.RelativePath} (CRC64 mismatch: {crcA:X16} vs {crcB:X16})");
                                                }
                                            }
                                            catch (Exception fileEx) when (fileEx is not OperationCanceledException)
                                            {
                                                mismatchesCrc.Add($"{metaA.RelativePath} (Error: {fileEx.Message})");
                                            }
                                            finally
                                            {
                                                if (!forceToken.IsCancellationRequested)
                                                {
                                                    long deltaAdjust = plannedBytes - pairReportedBytes;
                                                    if (deltaAdjust != 0)
                                                    {
                                                        Interlocked.Add(ref overallBytesProcessed, deltaAdjust);
                                                    }
                                                }

                                                Interlocked.Decrement(ref _activeWorkerCount);
                                                int currentProgress = Interlocked.Increment(ref processedCount);
                                                Interlocked.Exchange(ref _compareProcessedCount, currentProgress);
                                                if (currentProgress == compareTotalItems || TryConsumeThrottleWindow(ref lastOverallReportTicks, OverallByteProgressThrottleTicks))
                                                {
                                                    progress.Report(new ProgressReport
                                                    {
                                                        Type = ProgressReport.ReportType.OverallFileCompleted,
                                                        OverallProgress = currentProgress,
                                                        OverallBytesProcessed = Interlocked.Read(ref overallBytesProcessed)
                                                    });
                                                }
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        // Always clear the slot to Idle even when exiting via graceful or forced cancellation.
                                        progress.Report(new ProgressReport
                                        {
                                            Type = ProgressReport.ReportType.SlotUpdate,
                                            UpdateType = ProgressReport.SlotUpdateType.Finished,
                                            SlotIndex = slotIndex
                                        });
                                    }
                                }, gracefulToken));
                            }

                            await Task.WhenAll(consumerTasks);
                            hashingStopwatch.Stop();
                        }
                        else
                        {
                            Application.Current.Dispatcher.Invoke(() =>
                            {
                                UpdateOverallProgress(0, 0, "file pairs compared", 0, 0, showByteProgress: true);
                            });
                        }

                        // Logging results
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "CRC64 folder comparison complete." });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Matches: {matches}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Mismatches (Size/CRC64): {mismatchesCrc.Count}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Only in Folder A: {onlyInA.Count}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Only in Folder B: {onlyInB.Count}" });

                        if (totalBytesHashed > 0)
                        {
                            progress.Report(new ProgressReport
                            {
                                Type = ProgressReport.ReportType.StatusMessage,
                                Message = FormatThroughputSummary(totalBytesHashed, hashingStopwatch.Elapsed, workerThreads),
                                IsBold = true
                            });
                            throughputLogged = true;
                        }

                        if (mismatchesCrc.IsEmpty && onlyInA.Count == 0 && onlyInB.Count == 0)
                        {
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Successful comparison. No errors." });
                        }

                        // Report detailed errors (up to 5 samples each)
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            ReportErrors("Mismatched (Size/CRC64)", mismatchesCrc);
                            ReportErrors("Only in Folder A", onlyInA);
                            ReportErrors("Only in Folder B", onlyInB);
                        });

                        // Show MessageBox summary on UI thread
                        string summaryMessage = $"CRC64 Comparison complete for folders:\n" +
                                               $"1: {firstFolder}\n" +
                                               $"2: {secondFolder}\n\n" +
                                               $"Matches: {matches}\n" +
                                               $"Mismatches (Size/CRC64): {mismatchesCrc.Count}\n" +
                                               $"Only in Folder A: {onlyInA.Count}\n" +
                                               $"Only in Folder B: {onlyInB.Count}";
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            ThemedMessageBox.Show(this, summaryMessage, "CRC64 Comparison Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                        });
                    }
                    else if (type == ComparisonType.Sha256)
                    {
                        var mismatchesSha = new ConcurrentBag<string>();
                        var filesToHash = new List<FileComparisonMetadata>();
                        bool generateShaFiles = action is Sha256Action.GenerateOverwriteHidden or Sha256Action.GenerateOverwriteVisible;

                        // 1. Collect and remove .sha256 metadata files from content comparison; delete them if requested.
                        var shaKeysA = filesA.Keys.Where(k => k.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)).ToList();
                        var shaKeysB = filesB.Keys.Where(k => k.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)).ToList();
                        var shaPathsA = shaKeysA.Select(k => filesA[k].FullPath).ToList();
                        var shaPathsB = shaKeysB.Select(k => filesB[k].FullPath).ToList();

                        if (action == Sha256Action.DeleteExisting)
                        {
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Deleting existing .sha256 files in both folders..." });
                            int deletedCount = DeleteExistingSha256Files(shaPathsA.Concat(shaPathsB), progress);
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Deleted {deletedCount} existing .sha256 file(s)." });
                        }

                        foreach (var key in shaKeysA)
                        {
                            filesA.Remove(key);
                        }

                        foreach (var key in shaKeysB)
                        {
                            filesB.Remove(key);
                        }

                        // 2. For CompareExistingOnly, load and audit .sha256 coverage before doing anything else.
                        Sha256AuditResult? auditA = null;
                        Sha256AuditResult? auditB = null;
                        if (action == Sha256Action.CompareExistingOnly)
                        {
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Loading and auditing existing .sha256 files..." });
                            auditA = LoadExistingSha256HashesWithAudit(filesA, shaPathsA);
                            auditB = LoadExistingSha256HashesWithAudit(filesB, shaPathsB);

                            if (auditA.MissingCount > 0 || auditB.MissingCount > 0)
                            {
                                progress.Report(new ProgressReport
                                {
                                    Type = ProgressReport.ReportType.StatusMessage,
                                    Message = $"Comparison aborted: incomplete .sha256 coverage (missing hashes: {auditA.MissingCount} in Folder A, {auditB.MissingCount} in Folder B)."
                                });

                                Application.Current.Dispatcher.Invoke(() =>
                                {
                                    ReportErrors("Missing .sha256 entries in Folder A", auditA.MissingSamples);
                                    ReportErrors("Missing .sha256 entries in Folder B", auditB.MissingSamples);

                                    string abortMessage =
                                        "Comparison aborted because existing .sha256 files do not cover all files on disk.\n\n" +
                                        $"Missing hashes in Folder A: {auditA.MissingCount}\n" +
                                        $"Missing hashes in Folder B: {auditB.MissingCount}\n\n" +
                                        "Generate complete .sha256 files for both folders or choose an option that hashes files on disk.";
                                    ThemedMessageBox.Show(this, abortMessage, "Incomplete .sha256 Coverage", MessageBoxButton.OK, MessageBoxImage.Error);
                                });
                                return;
                            }

                            if (auditA.OrphanCount > 0 || auditB.OrphanCount > 0)
                            {
                                progress.Report(new ProgressReport
                                {
                                    Type = ProgressReport.ReportType.StatusMessage,
                                    Message = $"Warning: stale .sha256 entries found for files missing on disk ({auditA.OrphanCount} in Folder A, {auditB.OrphanCount} in Folder B). Continuing comparison of existing files."
                                });
                                Application.Current.Dispatcher.Invoke(() =>
                                {
                                    ReportErrors("Stale .sha256 entries in Folder A (missing on disk)", auditA.OrphanSamples);
                                    ReportErrors("Stale .sha256 entries in Folder B (missing on disk)", auditB.OrphanSamples);
                                });
                            }
                        }

                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Matching files and running size pre-checks..." });

                        // Phase 1: Match A to B and determine which files need disk hashing
                        foreach (var kvp in filesA)
                        {
                            gracefulToken.ThrowIfCancellationRequested();
                            string relativePath = kvp.Key;
                            var metaA = kvp.Value;

                            if (filesB.TryGetValue(relativePath, out var metaB))
                            {
                                if (metaA.Size == metaB.Size)
                                {
                                    if (action != Sha256Action.CompareExistingOnly)
                                    {
                                        filesToHash.Add(metaA);
                                        filesToHash.Add(metaB);
                                    }
                                }
                                else
                                {
                                    mismatchesSha.Add($"{relativePath} (size differs: {FormatFileSize(metaA.Size)} vs {FormatFileSize(metaB.Size)})");
                                    if (generateShaFiles)
                                    {
                                        filesToHash.Add(metaA);
                                        filesToHash.Add(metaB);
                                    }
                                }
                            }
                            else
                            {
                                onlyInA.Add(relativePath);
                                if (generateShaFiles)
                                {
                                    filesToHash.Add(metaA);
                                }
                            }
                        }

                        // Phase 2: Check for files in B only
                        foreach (var kvp in filesB)
                        {
                            gracefulToken.ThrowIfCancellationRequested();
                            string relativePath = kvp.Key;
                            var metaB = kvp.Value;

                            if (!filesA.ContainsKey(relativePath))
                            {
                                onlyInB.Add(relativePath);
                                if (generateShaFiles)
                                {
                                    filesToHash.Add(metaB);
                                }
                            }
                        }

                        var uniqueFilesToHash = filesToHash.Distinct().ToList();

                        if (uniqueFilesToHash.Count > 0)
                        {
                            compareTotalItems = uniqueFilesToHash.Count;
                            compareTotalBytes = uniqueFilesToHash.Sum(m => m.Size);
                            compareItemUnit = "files hashed";
                            compareShowBytes = true;
                            long overallBytesProcessed = 0;

                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Calculating SHA256 hashes for {compareTotalItems:N0} files ({FormatFileSize(compareTotalBytes)}) using {workerThreads} worker threads..." });

                            Application.Current.Dispatcher.Invoke(() =>
                            {
                                UpdateOverallProgress(0, compareTotalItems, compareItemUnit, 0, compareTotalBytes, showByteProgress: true);
                            });

                            int processedCount = 0;
                            long lastOverallReportTicks = 0;
                            var fileQueue = new ConcurrentQueue<FileComparisonMetadata>(uniqueFilesToHash);
                            var consumerTasks = new List<Task>();
                            hashingStopwatch.Start();

                            for (int i = 0; i < workerThreads; i++)
                            {
                                int slotIndex = i;
                                var slotProgress = new SlotProgressForwarder(slotIndex, progress);
                                consumerTasks.Add(Task.Run(async () =>
                                {
                                    long lastSlotReportTicks = 0;
                                    try
                                    {
                                        while (true)
                                        {
                                            _pauseGate.Wait(gracefulToken);
                                            gracefulToken.ThrowIfCancellationRequested();

                                            if (!fileQueue.TryDequeue(out var meta))
                                            {
                                                break;
                                            }

                                            Interlocked.Increment(ref _activeWorkerCount);
                                            long plannedBytes = meta.Size;
                                            long fileReportedBytes = 0;

                                            long nowTicks = Stopwatch.GetTimestamp();
                                            if (meta.Size > LargeFileThreshold || nowTicks - lastSlotReportTicks >= UiProgressThrottleTicks)
                                            {
                                                lastSlotReportTicks = nowTicks;
                                                progress.Report(new ProgressReport
                                                {
                                                    Type = ProgressReport.ReportType.SlotUpdate,
                                                    UpdateType = ProgressReport.SlotUpdateType.Started,
                                                    SlotIndex = slotIndex,
                                                    // Include the root folder name so files from Folder A and Folder B are distinguishable in the progress list.
                                                    FileName = meta.DisplayPath,
                                                    FileSize = FormatFileSize(meta.Size),
                                                    FullFileSize = meta.Size
                                                });
                                            }

                                            try
                                            {
                                                string hash = await CalculateSha256(
                                                    meta.FullPath,
                                                    forceToken,
                                                    slotProgress,
                                                    delta =>
                                                    {
                                                        fileReportedBytes += delta;
                                                        long liveBytes = Interlocked.Add(ref overallBytesProcessed, delta);
                                                        if (TryConsumeThrottleWindow(ref lastOverallReportTicks, OverallByteProgressThrottleTicks))
                                                        {
                                                            progress.Report(new ProgressReport
                                                            {
                                                                Type = ProgressReport.ReportType.OverallFileCompleted,
                                                                OverallProgress = Volatile.Read(ref processedCount),
                                                                OverallBytesProcessed = liveBytes
                                                            });
                                                        }
                                                    });
                                                meta.Sha256Hash = hash;
                                                Interlocked.Add(ref totalBytesHashed, plannedBytes);
                                            }
                                            catch (Exception fileEx) when (fileEx is not OperationCanceledException)
                                            {
                                                mismatchesSha.Add($"{meta.RelativePath} (Error: {fileEx.Message})");
                                            }
                                            finally
                                            {
                                                if (!forceToken.IsCancellationRequested)
                                                {
                                                    long deltaAdjust = plannedBytes - fileReportedBytes;
                                                    if (deltaAdjust != 0)
                                                    {
                                                        Interlocked.Add(ref overallBytesProcessed, deltaAdjust);
                                                    }
                                                }

                                                Interlocked.Decrement(ref _activeWorkerCount);
                                                int currentProgress = Interlocked.Increment(ref processedCount);
                                                Interlocked.Exchange(ref _compareProcessedCount, currentProgress);
                                                if (currentProgress == compareTotalItems || TryConsumeThrottleWindow(ref lastOverallReportTicks, OverallByteProgressThrottleTicks))
                                                {
                                                    progress.Report(new ProgressReport
                                                    {
                                                        Type = ProgressReport.ReportType.OverallFileCompleted,
                                                        OverallProgress = currentProgress,
                                                        OverallBytesProcessed = Interlocked.Read(ref overallBytesProcessed)
                                                    });
                                                }
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        // Always clear the slot to Idle even when exiting via graceful or forced cancellation.
                                        progress.Report(new ProgressReport
                                        {
                                            Type = ProgressReport.ReportType.SlotUpdate,
                                            UpdateType = ProgressReport.SlotUpdateType.Finished,
                                            SlotIndex = slotIndex
                                        });
                                    }
                                }, gracefulToken));
                            }

                            await Task.WhenAll(consumerTasks);
                            hashingStopwatch.Stop();
                        }
                        else
                        {
                            Application.Current.Dispatcher.Invoke(() =>
                            {
                                UpdateOverallProgress(0, 0, "files hashed", 0, 0, showByteProgress: true);
                            });
                        }

                        if (generateShaFiles)
                        {
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Saving/overwriting .sha256 files..." });
                            bool makeHidden = action == Sha256Action.GenerateOverwriteHidden;
                            SaveSha256Files(filesA, makeHidden, overwrite: true);
                            SaveSha256Files(filesB, makeHidden, overwrite: true);
                        }

                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Comparing SHA256 hashes..." });

                        // Phase 3: Compare results
                        foreach (var kvp in filesA)
                        {
                            gracefulToken.ThrowIfCancellationRequested();
                            string relativePath = kvp.Key;
                            var metaA = kvp.Value;

                            if (filesB.TryGetValue(relativePath, out var metaB))
                            {
                                if (metaA.Size == metaB.Size)
                                {
                                    if (string.Equals(metaA.Sha256Hash, metaB.Sha256Hash, StringComparison.OrdinalIgnoreCase))
                                    {
                                        matches++;
                                    }
                                    else
                                    {
                                        mismatchesSha.Add($"{relativePath} (SHA256 mismatch: {metaA.Sha256Hash ?? "unknown"} vs {metaB.Sha256Hash ?? "unknown"})");
                                    }
                                }
                            }
                        }

                        // Logging results
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "SHA256 folder comparison complete." });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Matches: {matches}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Mismatches (Size/SHA256): {mismatchesSha.Count}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Only in Folder A: {onlyInA.Count}" });
                        progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = $"Only in Folder B: {onlyInB.Count}" });

                        if (totalBytesHashed > 0)
                        {
                            progress.Report(new ProgressReport
                            {
                                Type = ProgressReport.ReportType.StatusMessage,
                                Message = FormatThroughputSummary(totalBytesHashed, hashingStopwatch.Elapsed, workerThreads),
                                IsBold = true
                            });
                            throughputLogged = true;
                        }

                        bool hasStaleShaEntries = (auditA?.OrphanCount ?? 0) > 0 || (auditB?.OrphanCount ?? 0) > 0;
                        if (mismatchesSha.IsEmpty && onlyInA.Count == 0 && onlyInB.Count == 0 && !hasStaleShaEntries)
                        {
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Successful comparison. No errors." });
                        }
                        else if (mismatchesSha.IsEmpty && onlyInA.Count == 0 && onlyInB.Count == 0 && hasStaleShaEntries)
                        {
                            progress.Report(new ProgressReport { Type = ProgressReport.ReportType.StatusMessage, Message = "Comparison complete with stale .sha256 entry warnings." });
                        }

                        // Report detailed errors (up to 5 samples each)
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            ReportErrors("Mismatched (Size/SHA256)", mismatchesSha);
                            ReportErrors("Only in Folder A", onlyInA);
                            ReportErrors("Only in Folder B", onlyInB);
                        });

                        // Show MessageBox summary on UI thread
                        string summaryMessage = $"SHA256 Comparison complete for folders:\n" +
                                               $"1: {firstFolder}\n" +
                                               $"2: {secondFolder}\n\n" +
                                               $"Matches: {matches}\n" +
                                               $"Mismatches (Size/SHA256): {mismatchesSha.Count}\n" +
                                               $"Only in Folder A: {onlyInA.Count}\n" +
                                               $"Only in Folder B: {onlyInB.Count}";
                        if (hasStaleShaEntries)
                        {
                            summaryMessage += $"\n\nWarning: Stale .sha256 entries found for files missing on disk:\n" +
                                              $"Folder A: {auditA?.OrphanCount ?? 0}\n" +
                                              $"Folder B: {auditB?.OrphanCount ?? 0}";
                        }
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            MessageBoxImage summaryIcon = hasStaleShaEntries ? MessageBoxImage.Warning : MessageBoxImage.Information;
                            ThemedMessageBox.Show(this, summaryMessage, "SHA256 Comparison Complete", MessageBoxButton.OK, summaryIcon);
                        });
                    }
                }, gracefulToken);
            }
            catch (OperationCanceledException)
            {
                if (_activeOperation == ActiveOperationKind.CompareFoldersWithShaWrite && _saveProgressOnCancel &&
                    capturedFilesA != null && capturedFilesB != null)
                {
                    bool makeHidden = action == Sha256Action.GenerateOverwriteHidden;
                    var partialA = capturedFilesA
                        .Where(kvp => !string.IsNullOrEmpty(kvp.Value.Sha256Hash))
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
                    var partialB = capturedFilesB
                        .Where(kvp => !string.IsNullOrEmpty(kvp.Value.Sha256Hash))
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);

                    if (partialA.Count > 0)
                    {
                        SaveSha256Files(partialA, makeHidden, overwrite: false);
                    }
                    if (partialB.Count > 0)
                    {
                        SaveSha256Files(partialB, makeHidden, overwrite: false);
                    }

                    LogMessage($"Folder comparison canceled. Saved {partialA.Count + partialB.Count} completed hash(es) to .sha256 files.");
                }
                else if (_activeOperation == ActiveOperationKind.CompareFoldersWithShaWrite && !_saveProgressOnCancel)
                {
                    LogMessage("Folder comparison canceled. Discarded all progress from this run (no .sha256 files written).");
                }
                else if (_cancellationState == CancellationState.ForcedCancelRequested)
                {
                    LogMessage("Folder comparison aborted by the user.");
                }
                else
                {
                    LogMessage("Folder comparison cancelled by the user.");
                }
            }
            catch (Exception ex)
            {
                LogMessage($"Error during folder comparison: {ex.Message}");
            }
            finally
            {
                hashingStopwatch.Stop();
                stopwatch.Stop();
                if (!throughputLogged && totalBytesHashed > 0)
                {
                    LogMessageBold(FormatThroughputSummary(totalBytesHashed, hashingStopwatch.Elapsed, workerThreads));
                }
                LogMessage($"Total elapsed time: {FormatElapsed(stopwatch.Elapsed)}");
                SetUiForOperationState(false);
                _cancellationState = CancellationState.NotCancelled;
                _activeOperation = ActiveOperationKind.None;
                _activeWorkerCount = 0;
                _compareProcessedCount = 0;
                _saveProgressOnCancel = true;
                _pauseGate?.Dispose();
                _pauseGate = null;
                _cancellationTokenSource?.Dispose();
                _forceCancellationTokenSource?.Dispose();
            }
        }
        else
        {
            LogMessage("Folder comparison cancelled from review dialog.");
        }
    }

    /// <summary>
    /// Asynchronously computes the lowercase hexadecimal SHA-256 digest of a file, reporting
    /// per-slot speed/ETA updates and incremental byte deltas roughly every 250 ms.
    /// </summary>
    /// <param name="filePath">Full path to the file to hash.</param>
    /// <param name="token">Cancellation token used to abort reading.</param>
    /// <param name="progress">Progress sink receiving per-worker slot updates.</param>
    /// <param name="onBytesRead">Optional callback receiving incremental bytes read since the previous invocation.</param>
    /// <returns>The lowercase hexadecimal SHA-256 hash string.</returns>
    private static async Task<string> CalculateSha256(
        string filePath,
        CancellationToken token,
        IProgress<ProgressReport> progress,
        Action<long>? onBytesRead = null)
    {
        const int bufferSize = 1024 * 64; // 64KB buffer
        var buffer = new byte[bufferSize];
        long totalBytesRead = 0;
        long reportedBytes = 0;
        var stopwatch = new Stopwatch();
        var lastReportTime = DateTime.MinValue;

        using var sha256 = SHA256.Create();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        long fileLength = stream.Length;

        int bytesRead;
        stopwatch.Start();
        try
        {
            while ((bytesRead = await stream.ReadAsync(buffer, token)) > 0)
            {
                sha256.TransformBlock(buffer, 0, bytesRead, null, 0);
                totalBytesRead += bytesRead;

                if (DateTime.UtcNow - lastReportTime > TimeSpan.FromMilliseconds(250))
                {
                    long delta = totalBytesRead - reportedBytes;
                    if (delta > 0)
                    {
                        reportedBytes = totalBytesRead;
                        onBytesRead?.Invoke(delta);
                    }

                    var elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
                    if (elapsedSeconds > 0)
                    {
                        var speed = (long)(totalBytesRead / elapsedSeconds);
                        var remainingBytes = fileLength - totalBytesRead;
                        var estimatedSecondsRemaining = speed > 0 ? (double)remainingBytes / speed : 0;
                        var percentage = (int)((double)totalBytesRead / fileLength * 100);

                        string statusText = $"{FormatFileSize(speed)}/s";
                        if (estimatedSecondsRemaining > 3)
                        {
                            statusText += $" {FormatTimeSpan(TimeSpan.FromSeconds(estimatedSecondsRemaining))}";
                        }

                        progress.Report(new ProgressReport
                        {
                            Type = ProgressReport.ReportType.SlotUpdate,
                            UpdateType = ProgressReport.SlotUpdateType.InProgress,
                            ProgressPercentage = percentage,
                            StatusText = statusText
                        });
                    }

                    lastReportTime = DateTime.UtcNow;
                }
            }
        }
        finally
        {
            // Flush trailing bytes for short files (<250 ms), final chunks, or partial reads before exit.
            long remainingDelta = totalBytesRead - reportedBytes;
            if (remainingDelta > 0)
            {
                onBytesRead?.Invoke(remainingDelta);
            }
        }

        sha256.TransformFinalBlock(buffer, 0, 0);
        return Convert.ToHexStringLower(sha256.Hash!);
    }

    /// <summary>
    /// Updates both the Actions menu Cancel item and the inline progress-view Cancel button so their
    /// label and enabled state remain synchronized across every operation phase.
    /// </summary>
    /// <param name="menuHeader">Header text for <see cref="CancelOperationMenuItem"/>, optionally containing a mnemonic underscore stripped for the inline button.</param>
    /// <param name="isEnabled"><see langword="true"/> to enable both cancel controls; <see langword="false"/> to disable them.</param>
    private void UpdateCancelControls(string menuHeader, bool isEnabled)
    {
        CancelOperationMenuItem.Header = menuHeader;
        CancelOperationMenuItem.IsEnabled = isEnabled;
        CancelOperationButton.Content = menuHeader.Replace("_", string.Empty, StringComparison.Ordinal);
        CancelOperationButton.IsEnabled = isEnabled;
    }

    /// <summary>
    /// Handles triggering the inline Cancel button or the Actions menu Cancel item: cancels fast
    /// read-only/file-attribute actions immediately, aborts active files immediately if already
    /// gracefully stopping, or pauses new files and opens <see cref="CancelOperationDialog"/> for hashing operations.
    /// </summary>
    private void CancelOperationButton_Click(object sender, RoutedEventArgs e)
    {
        // Fast single-click cancel for Benchmark, Existing .sha256 actions, Count Entries, and pre-hashing discovery/filter phases.
        if (_activeOperation is ActiveOperationKind.Benchmark or ActiveOperationKind.ExistingShaActions or ActiveOperationKind.CountEntries
            || _isPreHashingPhase)
        {
            _cancellationTokenSource?.Cancel();
            UpdateCancelControls("Canceling...", false);
            LogMessage(_activeOperation == ActiveOperationKind.Benchmark
                ? "Benchmark cancellation requested..."
                : "Operation cancellation requested...");
            return;
        }

        // Escape hatch if the user already chose "Finish active file(s)" and wants to interrupt a large active file now.
        if (_cancellationState == CancellationState.GracefulCancelRequested)
        {
            _cancellationState = CancellationState.ForcedCancelRequested;
            _forceCancellationTokenSource?.Cancel();
            UpdateCancelControls("Aborting...", false);
            LogMessage(_saveProgressOnCancel
                ? "Aborting active file(s) immediately (completed hashes will still be saved)..."
                : "Aborting active file(s) immediately (progress from this run will be discarded)...");
            return;
        }

        if (_cancellationState != CancellationState.NotCancelled)
        {
            return;
        }

        // 1. Pause dequeuing new files and suppress automatic folder flushes while the user decides.
        _pauseGate?.Reset();
        _activeCreateTracker?.SetSuppressFlushing(true);

        int activeFiles = Volatile.Read(ref _activeWorkerCount);
        string activeNote = activeFiles == 1 ? "1 file currently hashing" : $"{activeFiles} files currently hashing";
        bool showSaveOption = _activeOperation is ActiveOperationKind.CreateUpdate or ActiveOperationKind.CompareFoldersWithShaWrite;

        string operationTitle = _activeOperation switch
        {
            ActiveOperationKind.CreateUpdate => "Create/Update Operation",
            ActiveOperationKind.Verify => "Verify Operation",
            ActiveOperationKind.CompareFolders or ActiveOperationKind.CompareFoldersWithShaWrite => "Folder Comparison",
            _ => "Operation"
        };

        string statusSummary = _activeOperation switch
        {
            ActiveOperationKind.CreateUpdate when _activeCreateTracker != null =>
                $"Completed so far: {_activeCreateTracker.TotalCompletedFiles} file(s) across {_activeCreateTracker.CompletedFolderCount} finished folder(s) ({activeNote}).",
            ActiveOperationKind.CompareFolders or ActiveOperationKind.CompareFoldersWithShaWrite =>
                $"Processed so far: {Volatile.Read(ref _compareProcessedCount)} item(s) ({activeNote}).",
            _ =>
                $"Processed so far: {Volatile.Read(ref _totalFilesProcessed)} file(s) ({activeNote})."
        };

        string? saveSubtext = _activeOperation == ActiveOperationKind.CompareFoldersWithShaWrite
            ? "Uncheck to discard all hashes calculated during this run without modifying any .sha256 files."
            : null;

        var dialog = new CancelOperationDialog(operationTitle, statusSummary, showSaveOption, saveSubtext)
        {
            Owner = this
        };

        // 2. If the user closes the dialog or chooses Keep Running, flush any held folders and resume immediately.
        if (dialog.ShowDialog() != true)
        {
            if (_activeCreateTracker != null)
            {
                var resumeErrors = new ConcurrentBag<string>();
                _activeCreateTracker.FlushCompletedPendingDirectories(resumeErrors);
                ReportErrors("Processing", resumeErrors);
            }
            _pauseGate?.Set();
            return;
        }

        // 3. Apply the user's chosen stop timing and save/discard preference.
        _saveProgressOnCancel = showSaveOption && dialog.SaveCompletedHashes;
        _activeCreateTracker?.SetSuppressFlushing(!_saveProgressOnCancel);

        if (dialog.SelectedStopMode == CancelStopMode.AbortImmediately)
        {
            _cancellationState = CancellationState.ForcedCancelRequested;
            _cancellationTokenSource?.Cancel();
            _forceCancellationTokenSource?.Cancel();
            _pauseGate?.Set();
            UpdateCancelControls("Aborting...", false);
            LogMessage(_saveProgressOnCancel
                ? "Aborting active file(s) immediately (completed hashes will be saved)..."
                : "Aborting active file(s) immediately (discarding progress from this run)...");
        }
        else
        {
            _cancellationState = CancellationState.GracefulCancelRequested;
            _cancellationTokenSource?.Cancel();
            _pauseGate?.Set();
            UpdateCancelControls("Abort _Now", true);
            LogMessage(_saveProgressOnCancel
                ? "Stopping after active file(s) finish (completed hashes will be saved)..."
                : "Stopping after active file(s) finish (progress from this run will be discarded)...");
        }
    }

    /// <summary>
    /// Formats a human-readable total elapsed duration rounded to hundredths of a second.
    /// </summary>
    /// <param name="elapsed">Duration to format.</param>
    /// <returns>A formatted duration string without excessive fractional digits.</returns>
    internal static string FormatElapsed(TimeSpan elapsed)
    {
        return elapsed.TotalDays >= 1
            ? elapsed.ToString(@"d\.hh\:mm\:ss\.ff")
            : elapsed.ToString(@"hh\:mm\:ss\.ff");
    }

    /// <summary>
    /// Formats a summary line reporting average byte throughput, total bytes hashed, hashing duration, and worker thread count.
    /// </summary>
    /// <param name="totalBytes">Total bytes successfully hashed.</param>
    /// <param name="elapsed">Elapsed duration of the hashing phase.</param>
    /// <param name="workerThreads">Number of worker threads used during hashing.</param>
    /// <returns>A formatted throughput summary string for the status log.</returns>
    private static string FormatThroughputSummary(long totalBytes, TimeSpan elapsed, int workerThreads)
    {
        double seconds = Math.Max(0.001, elapsed.TotalSeconds);
        long bytesPerSec = (long)Math.Round(totalBytes / seconds);
        string threadLabel = workerThreads == 1 ? "1 thread" : $"{workerThreads} threads";
        return $"Average throughput: {FormatFileSize(bytesPerSec)}/s ({FormatFileSize(totalBytes)} in {FormatElapsed(elapsed)}, {threadLabel})";
    }

    internal static string FormatTimeSpan(TimeSpan t)
    {
        string formattedTime = t.TotalDays >= 1
            ? $"{t.Days}d {t.Hours}h {t.Minutes}m {t.Seconds}s"
            : t.TotalHours >= 1
                ? $"{t.Hours}h {t.Minutes}m {t.Seconds}s"
                : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{Math.Ceiling(t.TotalSeconds)}s";

        return $"(est. {formattedTime})";
    }

    internal static string FormatFileSize(long bytes)
    {
        var suf = new[] { "B", "KB", "MB", "GB", "TB", "PB", "EB" };
        if (bytes == 0)
        {
            return "0 B";
        }

        long absoluteBytes = Math.Abs(bytes);
        int place = Convert.ToInt32(Math.Floor(Math.Log(absoluteBytes, 1024)));
        double num = Math.Round(absoluteBytes / Math.Pow(1024, place), 1);
        return (Math.Sign(bytes) * num).ToString() + " " + suf[place];
    }

    private void ReportErrors(string category, IEnumerable<string> errors)
    {
        if (!errors.Any())
        {
            return;
        }

        const int MAX_SAMPLES = 5;
        int errorCount = errors.Count();
        LogMessage($"--- {category} Errors ({errorCount} total) ---");
        foreach (var detail in errors.Take(MAX_SAMPLES))
        {
            LogMessage($"{category.ToUpperInvariant()} ERROR: {detail}");
        }
        if (errorCount > MAX_SAMPLES)
        {
            LogMessage($"... {errorCount - MAX_SAMPLES} more {category.ToLowerInvariant()} errors.");
        }
    }

    /// <summary>
    /// Logs a section header and up to five sample entries with a caller-supplied item prefix,
    /// avoiding redundant <c>ERROR</c> labeling for non-error categories such as uncovered files.
    /// </summary>
    /// <param name="sectionHeader">Human-readable section title shown in the header line.</param>
    /// <param name="itemPrefix">Uppercase or label prefix prepended to each sample entry line.</param>
    /// <param name="moreLabel">Plural description appended when entries exceed the sample cap.</param>
    /// <param name="items">Entries to summarize in the status log.</param>
    private void ReportLogSamples(string sectionHeader, string itemPrefix, string moreLabel, IReadOnlyCollection<string> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        const int maxSamples = 5;
        LogMessage($"--- {sectionHeader} ({items.Count:N0} total) ---");
        foreach (string detail in items.Take(maxSamples))
        {
            LogMessage($"{itemPrefix}: {detail}");
        }
        if (items.Count > maxSamples)
        {
            LogMessage($"... {items.Count - maxSamples:N0} more {moreLabel}.");
        }
    }

    /// <summary>
    /// Lazily traverses checked tree nodes, expanding unloaded directories on demand and optionally
    /// reporting discovered directory and file counts roughly every 250 ms.
    /// </summary>
    /// <param name="items">Root nodes to traverse.</param>
    /// <param name="token">Cancellation token used to abort traversal.</param>
    /// <param name="onProgress">Optional callback invoked on the UI thread with <c>(dirsVisited, filesFound)</c>.</param>
    /// <returns>An asynchronous stream of checked <see cref="FileSystemItem"/> nodes.</returns>
    private async IAsyncEnumerable<FileSystemItem> GetCheckedItems(
        ObservableCollection<FileSystemItem> items,
        [EnumeratorCancellation] CancellationToken token,
        Action<int, int>? onProgress = null)
    {
        int dirsVisited = 0;
        int filesFound = 0;
        long lastReportTicks = Stopwatch.GetTimestamp();

        var stack = new Stack<FileSystemItem>(items.Reverse());
        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var item = stack.Pop();
            if (item.IsDirectory)
            {
                dirsVisited++;
            }
            else if (item.IsChecked == true)
            {
                filesFound++;
            }

            if (onProgress != null && TryConsumeThrottleWindow(ref lastReportTicks, OverallByteProgressThrottleTicks))
            {
                onProgress(dirsVisited, filesFound);
            }

            if (item.IsChecked == true)
            {
                yield return item;
            }
            if (item.IsDirectory && (item.IsChecked == true || item.IsChecked == null))
            {
                if (item.HasDummyChild)
                {
                    await Application.Current.Dispatcher.Invoke(async () =>
                    {
                        await LoadChildrenOnDemand(item, token);
                    });
                }
                foreach (var child in item.Children.Reverse())
                {
                    stack.Push(child);
                }
            }
        }
    }

    /// <summary>
    /// Lazily populates child directory and file nodes for <paramref name="fsi"/> using a single-pass
    /// OS enumeration so reparse points, root-level excluded folders, and excluded system files are skipped
    /// and file sizes are captured without extra syscalls.
    /// </summary>
    /// <param name="fsi">The directory tree node being expanded.</param>
    /// <param name="token">Cancellation token used to abort enumeration.</param>
    private async Task LoadChildrenOnDemand(FileSystemItem fsi, CancellationToken token)
    {
        if (!fsi.IsDirectory || !fsi.HasDummyChild)
        {
            return;
        }

        fsi.Children.Clear();
        fsi.HasDummyChild = false;

        try
        {
            List<(string Name, string FullPath, long Length)> dirs = [];
            List<(string Name, string FullPath, long Length)> files = [];
            int skippedExcludedDirs = 0;
            int skippedCloudFiles = 0;
            int skippedLockedOsFiles = 0;
            bool accessDenied = false;

            try
            {
                await Task.Run(() =>
                {
                    // Include Hidden and System entries so protected/hidden files remain visible, and surface ACL denials for Verify reporting.
                    var options = new EnumerationOptions
                    {
                        IgnoreInaccessible = false,
                        AttributesToSkip = FileAttributes.None,
                        ReturnSpecialDirectories = false
                    };

                    var entries = new FileSystemEnumerable<(string Name, string FullPath, bool IsDirectory, long Length)>(
                        fsi.FullPath,
                        static (ref entry) => (entry.FileName.ToString(), entry.ToFullPath(), entry.IsDirectory, entry.IsDirectory ? 0L : entry.Length),
                        options)
                    {
                        ShouldIncludePredicate = (ref entry) =>
                        {
                            token.ThrowIfCancellationRequested();
                            if (entry.IsDirectory)
                            {
                                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                {
                                    return false;
                                }

                                if (ShouldExcludeDirectory(fsi.FullPath, entry.FileName))
                                {
                                    skippedExcludedDirs++;
                                    return false;
                                }

                                return true;
                            }

                            if (IsCloudPlaceholder(entry.Attributes))
                            {
                                skippedCloudFiles++;
                                return false;
                            }

                            if (ShouldExcludeFileName(fsi.FullPath, entry.FileName))
                            {
                                skippedLockedOsFiles++;
                                return false;
                            }

                            return true;
                        }
                    };

                    foreach (var entry in entries)
                    {
                        if (entry.IsDirectory)
                        {
                            dirs.Add((entry.Name, entry.FullPath, 0L));
                        }
                        else
                        {
                            files.Add((entry.Name, entry.FullPath, entry.Length));
                        }
                    }

                    dirs.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath));
                    files.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath));
                }, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                accessDenied = true;
                LogMessage($"Access denied to directory: {fsi.FullPath}");
            }
            catch (Exception ex)
            {
                LogMessage($"Error reading contents for '{fsi.FullPath}': {ex.Message}");
            }

            fsi.SkippedExcludedDirCount = skippedExcludedDirs;
            fsi.SkippedCloudFileCount = skippedCloudFiles;
            fsi.SkippedLockedOsFileCount = skippedLockedOsFiles;
            fsi.IsAccessDenied = accessDenied;

            foreach (var dir in dirs)
            {
                token.ThrowIfCancellationRequested();
                var subDirItem = new FileSystemItem { Name = dir.Name, FullPath = dir.FullPath, IsDirectory = true, HasDummyChild = true, IsChecked = fsi.IsChecked, Parent = fsi };
                subDirItem.Children.Add(new FileSystemItem());
                fsi.Children.Add(subDirItem);
            }

            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                var fileItem = new FileSystemItem { Name = file.Name, FullPath = file.FullPath, IsDirectory = false, FileSize = file.Length, IsChecked = fsi.IsChecked, Parent = fsi };
                fsi.Children.Add(fileItem);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogMessage($"An unexpected error occurred while loading children for '{fsi.FullPath}': {ex.Message}");
        }
        finally
        {
            fsi.UpdateParentCheckState();
        }
    }


    private async void TreeViewItem_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem item && item.Header is FileSystemItem fsi)
        {
            e.Handled = true;
            try
            {
                await LoadChildrenOnDemand(fsi, CancellationToken.None);
            }
            finally
            {
            }
        }
    }

    private async Task RefreshTreeView(string drivePath)
    {
        try
        {
            List<FileSystemNodeData> rawDataRoots = await Task.Run(() => BuildDriveData(drivePath));

            ObservableCollection<FileSystemItem> uiTreeRoots = [];
            Dictionary<string, FileSystemItem> uiNodes = new(StringComparer.OrdinalIgnoreCase);
            foreach (var dataNode in rawDataRoots)
            {
                CreateUITreeNode(dataNode, null, uiTreeRoots, uiNodes);
            }
            SelectedItemsTreeView.ItemsSource = uiTreeRoots;
            IsProgrammaticallyUpdatingTree = true;
            try
            {
                foreach (var uiNode in uiNodes.Values.OrderByDescending(n => n.FullPath.Length))
                {
                    if (_explicitlySelectedPaths.Contains(uiNode.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                    {
                        if (uiNode.IsChecked != true)
                        {
                            uiNode.IsChecked = true;
                        }
                    }
                }

                foreach (var rootItem in uiTreeRoots)
                {
                    UpdateChildrenAndParentCheckStates(rootItem);
                }
            }
            finally
            {
                IsProgrammaticallyUpdatingTree = false;
            }

            if (!_isInitialLoadComplete)
            {
                LogMessage("Initial paths have been pre-selected. Ready.");
                _isInitialLoadComplete = true;
            }

            ScheduleExistingShaCountRefresh();
        }
        catch (Exception ex)
        {
            LogMessage($"An error occurred during TreeView loading: {ex.Message}");
        }
    }

    private static FileSystemItem CreateUITreeNode(FileSystemNodeData dataNode, FileSystemItem? parentItem, ObservableCollection<FileSystemItem> collectionToAddInto, Dictionary<string, FileSystemItem> uiNodes)
    {
        if (uiNodes.TryGetValue(dataNode.FullPath, out var existingUiItem))
        {
            return existingUiItem;
        }
        FileSystemItem uiItem = new()
        {
            Name = dataNode.Name,
            FullPath = dataNode.FullPath,
            IsDirectory = dataNode.IsDirectory,
            FileSize = dataNode.FileSize,
            IsExpanded = dataNode.ShouldBeExpanded,
            SkippedExcludedDirCount = dataNode.SkippedExcludedDirCount,
            SkippedCloudFileCount = dataNode.SkippedCloudFileCount,
            SkippedLockedOsFileCount = dataNode.SkippedLockedOsFileCount,
            IsAccessDenied = dataNode.IsAccessDenied,
            Parent = parentItem
        };
        uiNodes[dataNode.FullPath] = uiItem;
        if (dataNode.IsDirectory)
        {
            if (dataNode.ChildrenData.Count != 0)
            {
                foreach (var childData in dataNode.ChildrenData)
                {
                    CreateUITreeNode(childData, uiItem, uiItem.Children, uiNodes);
                }
                uiItem.HasDummyChild = false;
            }
            else if (dataNode.ChildrenData.Count == 0 && !dataNode.ShouldBeExpanded)
            {
                uiItem.Children.Add(new FileSystemItem());
                uiItem.HasDummyChild = true;
            }
        }
        collectionToAddInto.Add(uiItem);
        return uiItem;
    }

    private List<FileSystemNodeData> BuildDriveData(string drivePath)
    {
        var rootDataNodes = new List<FileSystemNodeData>();
        var allDataNodes = new Dictionary<string, FileSystemNodeData>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(drivePath))
        {
            string normalizedDrivePath = drivePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var driveNode = new FileSystemNodeData
            {
                Name = drivePath,
                FullPath = drivePath,
                IsDirectory = true,
                IsExplicitlySelected = _explicitlySelectedPaths.Contains(normalizedDrivePath),
                // Only one drive is shown at a time, so start with its root folder expanded.
                ShouldBeExpanded = true
            };
            allDataNodes[drivePath] = driveNode;
            rootDataNodes.Add(driveNode);
            PopulateDirectoryData(drivePath, driveNode, allDataNodes);
        }
        else
        {
            LogMessage($"Background: Drive '{drivePath}' does not exist or is not ready.");
        }
        return rootDataNodes;
    }

    /// <summary>
    /// Populates child directory and file metadata under <paramref name="currentPath"/> in a single OS
    /// enumeration pass, capturing file sizes while skipping reparse points, root-level excluded folders,
    /// and excluded system files.
    /// </summary>
    /// <param name="currentPath">Directory path to enumerate.</param>
    /// <param name="parentDataNode">Parent tree data node receiving discovered child nodes.</param>
    /// <param name="allDataNodes">Path-keyed lookup of all constructed tree nodes.</param>
    private void PopulateDirectoryData(string currentPath, FileSystemNodeData parentDataNode, Dictionary<string, FileSystemNodeData> allDataNodes)
    {
        List<(string Name, string FullPath)> dirs = [];
        List<(string Name, string FullPath, long Length)> files = [];
        int skippedExcludedDirs = 0;
        int skippedCloudFiles = 0;
        int skippedLockedOsFiles = 0;
        bool accessDenied = false;

        try
        {
            // Include Hidden and System entries so protected/hidden files remain visible, and surface ACL denials for Verify reporting.
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.None,
                ReturnSpecialDirectories = false
            };

            var entries = new FileSystemEnumerable<(string Name, string FullPath, bool IsDirectory, long Length)>(
                currentPath,
                static (ref entry) => (entry.FileName.ToString(), entry.ToFullPath(), entry.IsDirectory, entry.IsDirectory ? 0L : entry.Length),
                options)
            {
                ShouldIncludePredicate = (ref entry) =>
                {
                    if (entry.IsDirectory)
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            return false;
                        }

                        if (ShouldExcludeDirectory(currentPath, entry.FileName))
                        {
                            skippedExcludedDirs++;
                            return false;
                        }

                        return true;
                    }

                    if (IsCloudPlaceholder(entry.Attributes))
                    {
                        skippedCloudFiles++;
                        return false;
                    }

                    if (ShouldExcludeFileName(currentPath, entry.FileName))
                    {
                        skippedLockedOsFiles++;
                        return false;
                    }

                    return true;
                }
            };

            foreach (var entry in entries)
            {
                if (entry.IsDirectory)
                {
                    dirs.Add((entry.Name, entry.FullPath));
                }
                else
                {
                    files.Add((entry.Name, entry.FullPath, entry.Length));
                }
            }

            dirs.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath));
            files.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath));
        }
        catch (UnauthorizedAccessException)
        {
            accessDenied = true;
            Application.Current.Dispatcher.Invoke(() => LogMessage($"Access denied to directory: {currentPath}"));
        }
        catch (Exception ex)
        {
            Application.Current.Dispatcher.Invoke(() => LogMessage($"Error reading contents in '{currentPath}': {ex.Message}"));
        }

        parentDataNode.SkippedExcludedDirCount = skippedExcludedDirs;
        parentDataNode.SkippedCloudFileCount = skippedCloudFiles;
        parentDataNode.SkippedLockedOsFileCount = skippedLockedOsFiles;
        parentDataNode.IsAccessDenied = accessDenied;

        foreach (var dir in dirs)
        {
            string dirPath = dir.FullPath;
            string dirName = dir.Name;
            if (string.IsNullOrEmpty(dirName) && Directory.Exists(dirPath))
            {
                dirName = new DirectoryInfo(dirPath).Name;
            }

            if (string.IsNullOrEmpty(dirName) && Path.GetPathRoot(dirPath) == dirPath)
            {
                dirName = dirPath;
            }

            string normalizedDirPath = dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var dirNode = new FileSystemNodeData
            {
                Name = dirName,
                FullPath = dirPath,
                IsDirectory = true,
                IsExplicitlySelected = _explicitlySelectedPaths.Contains(normalizedDirPath),
                ShouldBeExpanded = _explicitlySelectedPaths.Any(p => p.StartsWith(normalizedDirPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) || _explicitlySelectedPaths.Contains(normalizedDirPath)
            };
            allDataNodes[dirPath] = dirNode;
            parentDataNode.ChildrenData.Add(dirNode);
            if (dirNode.ShouldBeExpanded)
            {
                PopulateDirectoryData(dirPath, dirNode, allDataNodes);
            }
        }

        foreach (var file in files)
        {
            var fileNode = new FileSystemNodeData
            {
                Name = file.Name,
                FullPath = file.FullPath,
                IsDirectory = false,
                FileSize = file.Length,
                IsExplicitlySelected = _explicitlySelectedPaths.Contains(file.FullPath),
                ShouldBeExpanded = false
            };
            allDataNodes[file.FullPath] = fileNode;
            parentDataNode.ChildrenData.Add(fileNode);
        }
    }


    private static void UpdateChildrenAndParentCheckStates(FileSystemItem item)
    {
        if (item.IsDirectory && item.Children.Count > 0 && !item.HasDummyChild)
        {
            foreach (var child in item.Children)
            {
                UpdateChildrenAndParentCheckStates(child);
            }
        }
        item.UpdateParentCheckState();
    }

    /// <summary>
    /// Handles right-clicking a tree node checkbox: for directories, loads immediate children if needed
    /// and toggles only direct files in that folder (excluding subfolders); for files, toggles the file.
    /// </summary>
    /// <param name="sender">The <see cref="CheckBox"/> that received the right-click.</param>
    /// <param name="e">Mouse button event arguments.</param>
    private async void TreeCheckBox_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not CheckBox { DataContext: FileSystemItem fsi } checkBox)
        {
            return;
        }

        e.Handled = true;
        if (_isRightClickToggling)
        {
            return;
        }

        if (!fsi.IsDirectory)
        {
            DismissRightClickNotice();
            fsi.IsChecked = fsi.IsChecked != true;
            return;
        }

        _isRightClickToggling = true;
        using IDisposable waitCursor = EnterWaitCursor();
        try
        {
            if (fsi.HasDummyChild)
            {
                await LoadChildrenOnDemand(fsi, CancellationToken.None);
            }

            bool? result = fsi.ToggleDirectFilesOnly();
            if (result is null)
            {
                string message = fsi.Children.Any(c => c.IsDirectory)
                    ? $"'{fsi.Name}' has no direct files (contains only subfolders).\nLeft-click its checkbox to include all subfolders."
                    : $"'{fsi.Name}' is empty — there are no files to select.";
                ShowRightClickNotice(checkBox, message);
            }
            else
            {
                DismissRightClickNotice();
            }
        }
        finally
        {
            _isRightClickToggling = false;
        }
    }

    /// <summary>
    /// Displays the themed <see cref="RightClickNoticePopup"/> anchored below <paramref name="target"/>
    /// with an explicit OK button so the message remains visible until the user dismisses it.
    /// </summary>
    /// <param name="target">The tree checkbox that triggered the notice.</param>
    /// <param name="message">Explanation shown inside the popup.</param>
    private void ShowRightClickNotice(UIElement target, string message)
    {
        RightClickNoticePopup.IsOpen = false;
        RightClickNoticePopup.PlacementTarget = target;
        RightClickNoticeText.Text = message;
        RightClickNoticePopup.IsOpen = true;
        RightClickNoticeOkButton.Focus();
    }

    /// <summary>
    /// Closes <see cref="RightClickNoticePopup"/> if it is currently open.
    /// </summary>
    private void DismissRightClickNotice()
    {
        if (RightClickNoticePopup.IsOpen)
        {
            RightClickNoticePopup.IsOpen = false;
        }
    }

    /// <summary>
    /// Handles clicking the OK button inside <see cref="RightClickNoticePopup"/>.
    /// </summary>
    /// <param name="sender">The OK button.</param>
    /// <param name="e">Routed click event arguments.</param>
    private void RightClickNoticeOkButton_Click(object sender, RoutedEventArgs e)
    {
        DismissRightClickNotice();
    }

    /// <summary>
    /// Allows pressing Escape to dismiss <see cref="RightClickNoticePopup"/> without affecting the main window.
    /// </summary>
    /// <param name="sender">The notice popup.</param>
    /// <param name="e">Keyboard event arguments.</param>
    private void RightClickNoticePopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DismissRightClickNotice();
            e.Handled = true;
        }
    }

    private void CopyAllToClipboard_Click(object sender, RoutedEventArgs e)
    {
        StringBuilder logContent = new();
        foreach (var item in StatusLogListBox.Items)
        {
            logContent.AppendLine(GetLogItemText(item));
        }
        try
        {
            Clipboard.SetText(logContent.ToString());
            LogMessage("All status log messages copied to clipboard.");
        }
        catch (Exception ex)
        {
            LogMessage($"Failed to copy all log messages to clipboard: {ex.Message}");
        }
    }

    private void CopySelectedRowsToClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (StatusLogListBox.SelectedItems.Count == 0)
        {
            LogMessage("No status log rows selected to copy.");
            return;
        }
        StringBuilder logContent = new();
        foreach (var item in StatusLogListBox.SelectedItems)
        {
            logContent.AppendLine(GetLogItemText(item));
        }
        try
        {
            Clipboard.SetText(logContent.ToString());
            LogMessage($"Copied {StatusLogListBox.SelectedItems.Count} selected status log row(s) to clipboard.");
        }
        catch (Exception ex)
        {
            LogMessage($"Failed to copy selected log messages to clipboard: {ex.Message}");
        }
    }

    /// <summary>
    /// Resolves the initial directory for log/report save dialogs: reuses <paramref name="lastUsedDirectory"/>
    /// when it still exists, otherwise defaults to the user's Documents folder.
    /// </summary>
    /// <param name="lastUsedDirectory">Previously chosen save directory, if any.</param>
    /// <returns>An existing directory path suitable for <see cref="Microsoft.Win32.SaveFileDialog"/>.</returns>
    internal static string GetDefaultLogDirectory(string? lastUsedDirectory)
    {
        return !string.IsNullOrWhiteSpace(lastUsedDirectory) && Directory.Exists(lastUsedDirectory)
            ? lastUsedDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    /// <summary>
    /// Formats a filename-safe timestamp such as <c>2026-12-27 at 10.49.18am</c>.
    /// </summary>
    /// <param name="timestamp">Local timestamp to format.</param>
    /// <returns>The formatted timestamp string without Windows-disallowed characters.</returns>
    internal static string FormatFileTimestamp(DateTime timestamp)
    {
        return timestamp.ToString("yyyy-MM-dd 'at' hh.mm.sstt", CultureInfo.InvariantCulture).ToLowerInvariant();
    }

    private void SaveSessionLog_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Session Log",
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
            DefaultExt = ".txt",
            InitialDirectory = GetDefaultLogDirectory(_lastSavedLogDirectory),
            FileName = $"ShaUtils session log {FormatFileTimestamp(DateTime.Now)}.txt"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        StringBuilder logContent = new();
        foreach (var item in StatusLogListBox.Items)
        {
            logContent.AppendLine(GetLogItemText(item));
        }

        try
        {
            File.WriteAllText(dialog.FileName, logContent.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _lastSavedLogDirectory = Path.GetDirectoryName(dialog.FileName);
            LogMessage($"Session log saved to: {dialog.FileName}");
        }
        catch (Exception ex)
        {
            LogMessage($"Failed to save session log: {ex.Message}");
            ThemedMessageBox.Show(this, $"Failed to save session log: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ClearStatusLog_Click(object sender, RoutedEventArgs e)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            StatusLogListBox.Items.Clear();
            LogMessage("Status log cleared.");
        });
    }

    private static string GetLogItemText(object? item)
    {
        return item is ListBoxItem lbi
            ? lbi.Content is string s ? s : lbi.Content?.ToString() ?? string.Empty
            : item?.ToString() ?? string.Empty;
    }

    /// <summary>
    /// Updates the mutually exclusive checkmarks under <c>Settings -&gt; Theme</c>.
    /// </summary>
    /// <param name="theme">The currently active application theme.</param>
    private void UpdateThemeMenuChecks(AppTheme theme)
    {
        ThemeLightMenuItem.IsChecked = theme == AppTheme.Light;
        ThemeMediumMenuItem.IsChecked = theme == AppTheme.Medium;
        ThemeDarkMenuItem.IsChecked = theme == AppTheme.Dark;
    }

    /// <summary>
    /// Applies and persists the theme selected from the <c>Settings -&gt; Theme</c> submenu.
    /// </summary>
    /// <param name="sender">The clicked theme menu item carrying an <see cref="AppTheme"/> tag name.</param>
    /// <param name="e">Routed click event arguments.</param>
    private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } &&
            Enum.TryParse<AppTheme>(tag, out var selectedTheme))
        {
            ThemeManager.ApplyTheme(selectedTheme);
            ThemeManager.SaveTheme(selectedTheme);
            UpdateThemeMenuChecks(selectedTheme);
        }
    }

    /// <summary>
    /// Closes the main window in response to <c>File -&gt; Exit</c>.
    /// </summary>
    /// <param name="sender">The <c>Exit</c> menu item.</param>
    /// <param name="e">Routed click event arguments.</param>
    private void ExitMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    /// <summary>
    /// Displays application version, runtime, and feature summary details for <c>Help -&gt; About ShaUtils</c>.
    /// </summary>
    /// <param name="sender">The <c>About ShaUtils</c> menu item.</param>
    /// <param name="e">Routed click event arguments.</param>
    private void AboutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        string message =
            $"{_baseTitle}\n" +
            $"Runtime: {RuntimeInformation.FrameworkDescription}\n\n" +
            "A Windows toolkit for creating, updating, verifying, counting, and comparing .sha256 hash files with multi-threaded drive benchmarking.";

        ThemedMessageBox.Show(
            this,
            message,
            "About ShaUtils",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    /// <summary>
    /// Routes global keyboard shortcuts declared in the menu bar (<c>F5</c>, <c>Ctrl+S</c>, and <c>Ctrl+C</c>).
    /// </summary>
    /// <param name="sender">The main window.</param>
    /// <param name="e">Keyboard event arguments.</param>
    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (RefreshDrivesMenuItem.IsEnabled)
            {
                e.Handled = true;
                await RefreshDrivesAsync(_selectedDriveItem?.Drive.Name);
            }
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (SaveSessionLogMenuItem.IsEnabled)
            {
                e.Handled = true;
                SaveSessionLog_Click(sender, e);
            }
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (StatusLogListBox.SelectedItems.Count > 0 || StatusLogListBox.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                CopySelectedRowsToClipboard_Click(sender, e);
            }
        }
    }

    private void LogMessage(string message, string? foregroundResourceKey = null, bool bold = false)
    {
        Dispatcher.Invoke(() =>
        {
            bool isBold = bold;
            if (foregroundResourceKey == null)
            {
                if (message.StartsWith("access denied", StringComparison.OrdinalIgnoreCase))
                {
                    foregroundResourceKey = "LogWarningBrush";
                }
                else if (message.Contains("Successful comparison. No errors."))
                {
                    foregroundResourceKey = "LogSuccessBrush";
                    isBold = true;
                }
                else if (message.Contains("ERROR:") || message.Contains("Error:") ||
                         ((message.Contains("mismatch") || message.Contains("Mismatch")) && !message.Trim().EndsWith(": 0", StringComparison.Ordinal)))
                {
                    foregroundResourceKey = "LogErrorBrush";
                }
            }

            var item = new ListBoxItem
            {
                Content = $"{DateTime.Now:HH:mm:ss}: {message}"
            };
            if (foregroundResourceKey != null)
            {
                // Bind via DynamicResource so existing log entries re-color automatically on theme switch.
                item.SetResourceReference(ForegroundProperty, foregroundResourceKey);
            }
            if (isBold)
            {
                item.FontWeight = FontWeights.Bold;
            }
            StatusLogListBox.Items.Add(item);
            StatusLogListBox.ScrollIntoView(item);
        });
    }

    /// <summary>
    /// Reads checksum entries from a <c>.sha256</c> manifest file via <see cref="Sha256Manifest.ReadFile"/>,
    /// logging any I/O errors to the status log.
    /// </summary>
    /// <param name="sha256FilePath">Full path to the <c>.sha256</c> manifest file.</param>
    /// <returns>A case-insensitive dictionary of parsed entries keyed by normalized file name.</returns>
    private Dictionary<string, Sha256Entry> ReadSha256File(string sha256FilePath)
    {
        try
        {
            return Sha256Manifest.ReadFile(sha256FilePath);
        }
        catch (Exception ex)
        {
            LogMessage($"Error reading .sha256 file '{sha256FilePath}': {ex.Message}");
            return new Dictionary<string, Sha256Entry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Writes checksum entries to a <c>.sha256</c> manifest file in GNU binary-mode UTF-8 (no BOM, LF endings)
    /// via <see cref="Sha256Manifest.WriteFile"/>, logging any I/O errors to the status log.
    /// </summary>
    /// <param name="sha256FilePath">Destination path for the <c>.sha256</c> manifest file.</param>
    /// <param name="entries">Checksum entries to write.</param>
    private void WriteSha256File(string sha256FilePath, List<Sha256Entry> entries)
    {
        try
        {
            Sha256Manifest.WriteFile(sha256FilePath, entries);
        }
        catch (Exception ex)
        {
            LogMessage($"Error writing .sha256 file '{sha256FilePath}': {ex.Message}");
        }
    }

    private void SaveSha256Files(Dictionary<string, FileComparisonMetadata> files, bool makeHidden, bool overwrite)
    {
        var filesByDir = files.Values.GroupBy(f => Path.GetDirectoryName(f.FullPath) ?? string.Empty);
        foreach (var group in filesByDir)
        {
            if (string.IsNullOrEmpty(group.Key))
            {
                continue;
            }

            string dirPath = group.Key;
            string sha256FileName = Path.GetPathRoot(dirPath) == dirPath ? ".sha256" : Path.GetFileName(dirPath) + ".sha256";
            string sha256FilePath = Path.Combine(dirPath, sha256FileName);

            var shaEntries = overwrite
                ? new Dictionary<string, Sha256Entry>(StringComparer.OrdinalIgnoreCase)
                : ReadSha256File(sha256FilePath);

            foreach (var file in group)
            {
                if (!string.IsNullOrEmpty(file.Sha256Hash))
                {
                    string fileName = Path.GetFileName(file.FullPath);
                    shaEntries[fileName] = new Sha256Entry(file.Sha256Hash, fileName);
                }
            }

            try
            {
                if (File.Exists(sha256FilePath))
                {
                    File.SetAttributes(sha256FilePath, File.GetAttributes(sha256FilePath) & ~FileAttributes.ReadOnly & ~FileAttributes.Hidden);
                }
                WriteSha256File(sha256FilePath, [.. shaEntries.Values]);
                if (makeHidden)
                {
                    File.SetAttributes(sha256FilePath, File.GetAttributes(sha256FilePath) | FileAttributes.Hidden);
                }
            }
            catch (Exception ex)
            {
                LogMessage($"Error writing SHA256 file '{sha256FilePath}': {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Deletes the specified .sha256 files from disk, clearing ReadOnly/Hidden attributes if necessary.
    /// </summary>
    /// <param name="sha256Paths">Full paths of the .sha256 files to delete.</param>
    /// <param name="progress">Progress reporter for logging deletion failures.</param>
    /// <returns>The number of files successfully deleted.</returns>
    private static int DeleteExistingSha256Files(IEnumerable<string> sha256Paths, IProgress<ProgressReport> progress)
    {
        int deletedCount = 0;
        foreach (string path in sha256Paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly & ~FileAttributes.Hidden);
                    File.Delete(path);
                    deletedCount++;
                }
            }
            catch (Exception ex)
            {
                progress.Report(new ProgressReport
                {
                    Type = ProgressReport.ReportType.StatusMessage,
                    Message = $"Error deleting '{path}': {ex.Message}"
                });
            }
        }
        return deletedCount;
    }

    /// <summary>
    /// Summarizes coverage and stale-entry findings when loading existing .sha256 files.
    /// </summary>
    private sealed class Sha256AuditResult
    {
        public int MissingCount { get; set; }
        public List<string> MissingSamples { get; } = [];
        public int OrphanCount { get; set; }
        public List<string> OrphanSamples { get; } = [];
    }

    /// <summary>
    /// Loads hashes from existing .sha256 files into <paramref name="files"/> while auditing for missing coverage and orphan entries.
    /// </summary>
    /// <param name="files">Map of relative paths to file metadata (excluding .sha256 files).</param>
    /// <param name="discoveredSha256Paths">All .sha256 file paths discovered during the folder scan.</param>
    /// <returns>An audit result detailing files missing hashes and .sha256 entries with no file on disk.</returns>
    private Sha256AuditResult LoadExistingSha256HashesWithAudit(Dictionary<string, FileComparisonMetadata> files, IEnumerable<string> discoveredSha256Paths)
    {
        var result = new Sha256AuditResult();
        var checkedShaFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Check every directory that has files on disk for complete .sha256 coverage and orphan entries.
        var filesByDir = files.Values.GroupBy(f => Path.GetDirectoryName(f.FullPath) ?? string.Empty);
        foreach (var group in filesByDir)
        {
            if (string.IsNullOrEmpty(group.Key))
            {
                continue;
            }

            string dirPath = group.Key;
            string sha256FileName = Path.GetPathRoot(dirPath) == dirPath ? ".sha256" : Path.GetFileName(dirPath) + ".sha256";
            string sha256FilePath = Path.Combine(dirPath, sha256FileName);
            checkedShaFiles.Add(sha256FilePath);

            var shaEntries = File.Exists(sha256FilePath)
                ? ReadSha256File(sha256FilePath)
                : new Dictionary<string, Sha256Entry>(StringComparer.OrdinalIgnoreCase);

            var diskFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in group)
            {
                string fileName = Path.GetFileName(file.FullPath);
                diskFileNames.Add(fileName);

                if (shaEntries.TryGetValue(fileName, out var entry) && !string.IsNullOrEmpty(entry.Hash))
                {
                    file.Sha256Hash = entry.Hash;
                }
                else
                {
                    result.MissingCount++;
                    result.MissingSamples.Add(file.RelativePath);
                }
            }

            foreach (var entryName in shaEntries.Keys)
            {
                if (!diskFileNames.Contains(entryName) && !entryName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    result.OrphanCount++;
                    result.OrphanSamples.Add(Path.Combine(dirPath, entryName));
                }
            }
        }

        // 2. Also audit any ShaUtils manifest .sha256 files in directories where all non-.sha256 files were deleted from disk.
        foreach (string shaPath in discoveredSha256Paths)
        {
            if (checkedShaFiles.Contains(shaPath) || !File.Exists(shaPath))
            {
                continue;
            }

            string dirPath = Path.GetDirectoryName(shaPath) ?? string.Empty;
            if (string.IsNullOrEmpty(dirPath))
            {
                continue;
            }

            // Ignore unrelated .sha256 files (e.g., archived/external manifests) that do not match this directory's ShaUtils manifest name.
            string expectedManifestName = Path.GetPathRoot(dirPath) == dirPath ? ".sha256" : Path.GetFileName(dirPath) + ".sha256";
            if (!string.Equals(Path.GetFileName(shaPath), expectedManifestName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var shaEntries = ReadSha256File(shaPath);
            foreach (var entryName in shaEntries.Keys)
            {
                if (!entryName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    result.OrphanCount++;
                    result.OrphanSamples.Add(Path.Combine(dirPath, entryName));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Stores file metadata collected during folder comparison scans.
    /// </summary>
    private sealed class FileComparisonMetadata
    {
        /// <summary>Gets or sets the path relative to the compared root folder.</summary>
        public string RelativePath { get; set; } = string.Empty;

        /// <summary>Gets or sets the display path prefixed with the compared root folder name for UI progress rows.</summary>
        public string DisplayPath { get; set; } = string.Empty;

        /// <summary>Gets or sets the full filesystem path of the file.</summary>
        public string FullPath { get; set; } = string.Empty;

        /// <summary>Gets or sets the file size in bytes.</summary>
        public long Size { get; set; }

        /// <summary>Gets or sets the last write timestamp in UTC.</summary>
        public DateTime LastWriteTimeUtc { get; set; }

        /// <summary>Gets or sets the cached or calculated SHA256 hash string.</summary>
        public string? Sha256Hash { get; set; }
    }

    /// <summary>
    /// Recursively scans a folder and builds a map of relative paths to file metadata.
    /// </summary>
    /// <param name="folderPath">The root folder path to scan.</param>
    /// <param name="skipLargeFiles">Whether to exclude files matching <see cref="LargeFileExtensions"/>.</param>
    /// <param name="token">Cancellation token to abort the scan.</param>
    /// <returns>A case-insensitive dictionary keyed by relative path within <paramref name="folderPath"/>.</returns>
    private async Task<Dictionary<string, FileComparisonMetadata>> ScanFolderAsync(string folderPath, bool skipLargeFiles, CancellationToken token)
    {
        var metadataMap = new Dictionary<string, FileComparisonMetadata>(StringComparer.OrdinalIgnoreCase);

        // Derive the root folder label for UI display, falling back to the drive/root prefix when GetFileName is empty (e.g., "C:\").
        string trimmedRoot = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootFolderName = Path.GetFileName(trimmedRoot);
        string displayPrefix = string.IsNullOrEmpty(rootFolderName) ? trimmedRoot : rootFolderName;

        var dirsToProcess = new Stack<string>();
        dirsToProcess.Push(folderPath);

        while (dirsToProcess.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string currentDir = dirsToProcess.Pop();

            // 1. Process files in currentDir
            try
            {
                var files = Directory.GetFiles(currentDir);
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    string fileName = Path.GetFileName(file);

                    var fileInfo = new FileInfo(file);

                    // Skip cloud-only placeholders and active-OS locked files.
                    if (ShouldExcludeFile(currentDir, fileName, fileInfo.Attributes))
                    {
                        continue;
                    }

                    if (skipLargeFiles && LargeFileExtensions.Contains(Path.GetExtension(fileName)))
                    {
                        continue;
                    }

                    string relativePath = Path.GetRelativePath(folderPath, file);
                    string displayPath = string.IsNullOrEmpty(displayPrefix)
                        ? relativePath
                        : $"{displayPrefix}{Path.DirectorySeparatorChar}{relativePath}";

                    metadataMap[relativePath] = new FileComparisonMetadata
                    {
                        RelativePath = relativePath,
                        DisplayPath = displayPath,
                        FullPath = file,
                        Size = fileInfo.Length,
                        LastWriteTimeUtc = fileInfo.LastWriteTimeUtc
                    };
                }
            }
            catch (UnauthorizedAccessException)
            {
                LogMessage($"Access denied to files in directory: {currentDir}");
            }
            catch (Exception ex)
            {
                LogMessage($"Error scanning files in '{currentDir}': {ex.Message}");
            }

            // 2. Process subdirectories in currentDir
            try
            {
                var subDirs = Directory.GetDirectories(currentDir);
                foreach (var subDir in subDirs)
                {
                    token.ThrowIfCancellationRequested();
                    string dirName = Path.GetFileName(subDir);
                    if (ShouldExcludeDirectory(currentDir, dirName))
                    {
                        continue;
                    }

                    dirsToProcess.Push(subDir);
                }
            }
            catch (UnauthorizedAccessException)
            {
                LogMessage($"Access denied to directories in: {currentDir}");
            }
            catch (Exception ex)
            {
                LogMessage($"Error listing subdirectories in '{currentDir}': {ex.Message}");
            }

            // Yield to keep UI responsive
            await Task.Yield();
        }

        return metadataMap;
    }

    #region Start Menu Integration

    private void InitializeStartMenuButton()
    {
        try
        {
            string shortcutPath = GetShortcutPath();
            string installedExe = GetInstalledExePath();
            bool shortcutExists = File.Exists(shortcutPath);
            bool exeExists = File.Exists(installedExe);

            LogMessage($"[Start Menu Diagnostics] Shortcut: {shortcutPath} (Exists: {shortcutExists})");
            LogMessage($"[Start Menu Diagnostics] Installed Exe: {installedExe} (Exists: {exeExists})");

            bool installed = shortcutExists && exeExists;
            bool runningFromInstalled = IsRunningFromInstalledPath();

            AddToStartMenuMenuItem.IsEnabled = !installed;
            UpdateStartMenuMenuItem.IsEnabled = installed && !runningFromInstalled;
            RemoveFromStartMenuMenuItem.IsEnabled = installed;
        }
        catch (Exception ex)
        {
            LogMessage($"[Start Menu Error] Error initializing menu: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts Start Menu installation from <c>File -&gt; Start Menu Integration -&gt; Add to Start Menu</c>.
    /// </summary>
    /// <param name="sender">The clicked menu item.</param>
    /// <param name="e">Routed click event arguments.</param>
    private void AddToStartMenuMenuItem_Click(object sender, RoutedEventArgs e)
    {
        InstallStartMenuShortcut();
    }

    /// <summary>
    /// Updates the installed Start Menu copy from <c>File -&gt; Start Menu Integration -&gt; Update Start Menu Version</c>.
    /// </summary>
    /// <param name="sender">The clicked menu item.</param>
    /// <param name="e">Routed click event arguments.</param>
    private void UpdateStartMenuMenuItem_Click(object sender, RoutedEventArgs e)
    {
        UpdateStartMenuVersion();
    }

    /// <summary>
    /// Removes the Start Menu shortcut and installed copy from <c>File -&gt; Start Menu Integration -&gt; Remove from Start Menu</c>.
    /// </summary>
    /// <param name="sender">The clicked menu item.</param>
    /// <param name="e">Routed click event arguments.</param>
    private void RemoveFromStartMenuMenuItem_Click(object sender, RoutedEventArgs e)
    {
        UninstallStartMenuShortcut();
    }

    private static string GetInstalledExePath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "ShaUtils", "ShaUtils.exe");
    }

    private static string GetShortcutPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "ShaUtils.lnk");
    }

    private static bool IsRunningFromInstalledPath()
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(currentExe))
        {
            return false;
        }

        string installedExe = GetInstalledExePath();
        return string.Equals(
            Path.GetFullPath(currentExe),
            Path.GetFullPath(installedExe),
            StringComparison.OrdinalIgnoreCase);
    }

    private void InstallStartMenuShortcut()
    {
        var dialog = new StartMenuDialog { Owner = this };
        dialog.ConfigureForInstall();
        if (dialog.ShowDialog() == true)
        {
            try
            {
                string? currentExe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(currentExe))
                {
                    string errMsg = "Could not determine current executable path.";
                    ThemedMessageBox.Show(errMsg, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    LogMessage($"[Start Menu Error] {errMsg}", "LogErrorBrush", bold: false);
                    return;
                }

                string installedExe = GetInstalledExePath();
                string installedDir = Path.GetDirectoryName(installedExe)!;

                // Ensure target directory exists
                if (!Directory.Exists(installedDir))
                {
                    Directory.CreateDirectory(installedDir);
                }

                // Copy executable
                File.Copy(currentExe, installedExe, overwrite: true);

                // Create shortcut
                CreateShortcut(installedExe, GetShortcutPath());

                ThemedMessageBox.Show("ShaUtils has been added to your Start Menu!", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
                LogMessage("[Start Menu] Integration added successfully.", "LogSuccessBrush", bold: true);
                InitializeStartMenuButton();
            }
            catch (Exception ex)
            {
                ThemedMessageBox.Show($"Failed to add to Start Menu: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                LogMessage($"[Start Menu Error] Failed to add: {ex.Message}", "LogErrorBrush", bold: false);
            }
        }
    }

    /// <summary>
    /// Returns the 4-part version of the currently running ShaUtils executable, if available.
    /// </summary>
    /// <returns>The parsed <see cref="Version"/> or <see langword="null"/> if unavailable.</returns>
    private static Version? GetCurrentAppVersion()
    {
        return typeof(MainWindow).Assembly.GetName().Version
            ?? TryGetExecutableVersion(Environment.ProcessPath);
    }

    /// <summary>
    /// Reads and parses the PE file version metadata of the executable at <paramref name="exePath"/>.
    /// </summary>
    /// <param name="exePath">Full path to the executable file to inspect.</param>
    /// <returns>The parsed <see cref="Version"/> or <see langword="null"/> if missing or unreadable.</returns>
    private static Version? TryGetExecutableVersion(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return null;
        }

        try
        {
            string? fileVersion = FileVersionInfo.GetVersionInfo(exePath).FileVersion;
            return Version.TryParse(fileVersion, out Version? parsed) ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Checks off the UI thread whether a Start Menu installation exists with an older version than
    /// the currently running executable, and prompts the user to update if so.
    /// </summary>
    private async Task CheckForNewerStartMenuUpdateAsync()
    {
        (bool shouldPrompt, Version? runningVersion, Version? installedVersion) = await Task.Run(() =>
        {
            try
            {
                string shortcutPath = GetShortcutPath();
                string installedExe = GetInstalledExePath();
                if (!File.Exists(shortcutPath) || !File.Exists(installedExe) || IsRunningFromInstalledPath())
                {
                    return (false, null, null);
                }

                Version? current = GetCurrentAppVersion();
                Version? installed = TryGetExecutableVersion(installedExe);
                return current != null && installed != null && current > installed
                    ? (true, current, installed)
                    : (false, current, installed);
            }
            catch
            {
                return (false, null, null);
            }
        });

        if (shouldPrompt)
        {
            UpdateStartMenuVersion(isStartupPrompt: true, runningVersion, installedVersion);
        }
    }

    /// <summary>
    /// Prompts the user to replace the installed Start Menu copy with the currently running executable,
    /// optionally backing up the previous version to Downloads, and reports the result in a single dialog.
    /// </summary>
    /// <param name="isStartupPrompt"><see langword="true"/> when launched automatically at startup for a newer build; <see langword="false"/> for the manual menu action.</param>
    /// <param name="runningVersion">Version of the currently running executable, if already resolved.</param>
    /// <param name="installedVersion">Version of the existing Start Menu executable, if already resolved.</param>
    private void UpdateStartMenuVersion(bool isStartupPrompt = false, Version? runningVersion = null, Version? installedVersion = null)
    {
        string installedExe = GetInstalledExePath();
        runningVersion ??= GetCurrentAppVersion();
        installedVersion ??= TryGetExecutableVersion(installedExe);

        var dialog = new StartMenuDialog { Owner = this };
        dialog.ConfigureForUpdate(runningVersion, installedVersion, isStartupPrompt);
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            string? currentExe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(currentExe))
            {
                string errMsg = "Could not determine current executable path.";
                ThemedMessageBox.Show(errMsg, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                LogMessage($"[Start Menu Error] {errMsg}", "LogErrorBrush", bold: false);
                return;
            }

            string installedDir = Path.GetDirectoryName(installedExe)!;

            // 1. Optionally back up the previous Start Menu version to Downloads before overwriting.
            string? backupPath = null;
            if (dialog.MoveToDownloadsChecked && File.Exists(installedExe))
            {
                backupPath = SaveCopyToDownloads(installedExe);
            }

            // 2. Replace the installed executable and refresh the Start Menu shortcut.
            if (!Directory.Exists(installedDir))
            {
                Directory.CreateDirectory(installedDir);
            }

            File.Copy(currentExe, installedExe, overwrite: true);
            CreateShortcut(installedExe, GetShortcutPath());

            // 3. Report update success and any backup path in a single combined dialog.
            string completionMessage = runningVersion != null
                ? $"Start Menu version has been updated to v{runningVersion}!"
                : "Start Menu version has been updated!";
            if (backupPath != null)
            {
                completionMessage += "\n\n" + (installedVersion != null
                    ? $"A copy of the previous version (v{installedVersion}) was saved to:\n{backupPath}"
                    : $"A copy of the previous version was saved to:\n{backupPath}");
            }

            ThemedMessageBox.Show(this, completionMessage, "Start Menu Updated", MessageBoxButton.OK, MessageBoxImage.Information);
            LogMessage(
                runningVersion != null
                    ? $"[Start Menu] Installed version updated successfully to v{runningVersion}."
                    : "[Start Menu] Installed version updated successfully.",
                "LogSuccessBrush",
                bold: true);
            InitializeStartMenuButton();
        }
        catch (Exception ex)
        {
            ThemedMessageBox.Show($"Failed to update Start Menu version: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            LogMessage($"[Start Menu Error] Failed to update: {ex.Message}", "LogErrorBrush", bold: false);
        }
    }

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    /// <summary>
    /// Resolves the current user's Downloads folder path, honoring Windows Known Folder redirection
    /// (e.g., when Downloads has been moved to another drive).
    /// </summary>
    /// <returns>The resolved Downloads directory path.</returns>
    private static string GetDownloadsFolderPath()
    {
        // 1. Query the Windows Known Folders API so redirected Downloads folders (e.g., D:\Downloads) are honored.
        IntPtr pathPtr = IntPtr.Zero;
        try
        {
            int hr = SHGetKnownFolderPath(in FolderIdDownloads, 0, IntPtr.Zero, out pathPtr);
            if (hr == 0 && pathPtr != IntPtr.Zero)
            {
                string? knownPath = Marshal.PtrToStringUni(pathPtr);
                if (!string.IsNullOrWhiteSpace(knownPath))
                {
                    return knownPath;
                }
            }
        }
        finally
        {
            if (pathPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pathPtr);
            }
        }

        // 2. Fall back to the default profile Downloads folder if the Known Folder lookup fails.
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>
    /// Copies <paramref name="sourceExePath"/> into the user's Downloads folder without overwriting existing backups.
    /// </summary>
    /// <param name="sourceExePath">Full path to the executable file to back up.</param>
    /// <returns>The destination file path written in the Downloads folder.</returns>
    private static string SaveCopyToDownloads(string sourceExePath)
    {
        string downloadsDir = GetDownloadsFolderPath();
        Directory.CreateDirectory(downloadsDir);

        string destPath = Path.Combine(downloadsDir, "ShaUtils.exe");

        // Handle naming collisions cleanly so existing backups are never overwritten.
        int counter = 1;
        while (File.Exists(destPath))
        {
            destPath = Path.Combine(downloadsDir, $"ShaUtils ({counter}).exe");
            counter++;
        }

        File.Copy(sourceExePath, destPath, overwrite: false);
        return destPath;
    }

    private void UninstallStartMenuShortcut()
    {
        bool runningFromInstalled = IsRunningFromInstalledPath();
        var dialog = new StartMenuDialog { Owner = this };
        dialog.ConfigureForUninstall();

        if (dialog.ShowDialog() == true)
        {
            try
            {
                // 1. Move to Downloads if checked
                if (dialog.MoveToDownloadsChecked)
                {
                    string? currentExe = Environment.ProcessPath;
                    if (string.IsNullOrEmpty(currentExe))
                    {
                        ThemedMessageBox.Show("Could not determine current executable path.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }

                    string destPath = SaveCopyToDownloads(currentExe);
                    ThemedMessageBox.Show($"A copy of ShaUtils has been saved to:\n{destPath}", "Saved Copy", MessageBoxButton.OK, MessageBoxImage.Information);
                }

                // 2. Delete the Start Menu shortcut
                string shortcutPath = GetShortcutPath();
                if (File.Exists(shortcutPath))
                {
                    File.Delete(shortcutPath);
                }

                // 3. Handle file deletion
                string installedExe = GetInstalledExePath();
                string installedDir = Path.GetDirectoryName(installedExe)!;

                if (runningFromInstalled)
                {
                    LogMessage("[Start Menu] Integration removed, shutting down for cleanup.", "LogSuccessBrush", bold: true);
                    // Spawn a detached CMD process to delete this executable and its parent folder after exit.
                    string cmdArgs = $"/C timeout /T 1 & del /F /Q \"{installedExe}\" & rmdir \"{installedDir}\"";

                    var startInfo = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = cmdArgs,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };

                    Process.Start(startInfo);

                    // Exit the application immediately so files are unlocked.
                    Application.Current.Shutdown();
                }
                else
                {
                    // We are running from a portable location. Just delete the installed file directly!
                    if (File.Exists(installedExe))
                    {
                        File.Delete(installedExe);
                    }
                    if (Directory.Exists(installedDir))
                    {
                        try { Directory.Delete(installedDir); } catch { }
                    }

                    ThemedMessageBox.Show("ShaUtils has been removed from your Start Menu.", "Removed", MessageBoxButton.OK, MessageBoxImage.Information);
                    LogMessage("[Start Menu] Integration removed successfully.", "LogSuccessBrush", bold: true);
                    InitializeStartMenuButton();
                }
            }
            catch (Exception ex)
            {
                ThemedMessageBox.Show($"Failed to remove from Start Menu: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                LogMessage($"[Start Menu Error] Failed to remove: {ex.Message}", "LogErrorBrush", bold: false);
            }
        }
    }

    private static void CreateShortcut(string targetPath, string shortcutPath)
    {
        var link = (IShellLinkW)new ShellLinkClass();
        link.SetPath(targetPath);
        link.SetWorkingDirectory(Path.GetDirectoryName(targetPath)!);
        var file = (IPersistFile)link;
        file.Save(shortcutPath, false);
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, out WIN32_FIND_DATAW pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkClass
    {
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    #endregion
}