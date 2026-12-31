using System.Collections.Concurrent;
using System.IO;

namespace ShaUtils;

/// <summary>
/// Tracks per-directory hashing completion during a Create/Update run so each folder's
/// <c>.sha256</c> manifest is flushed incrementally as soon as all of its files finish,
/// while supporting exact byte-for-byte rollback if the user cancels and discards progress.
/// </summary>
public sealed class CreateRunTracker
{
    private sealed class DirectoryState(string directoryPath, string sha256FilePath, int remainingFiles)
    {
        public string DirectoryPath { get; } = directoryPath;
        public string Sha256FilePath { get; } = sha256FilePath;
        public int RemainingFiles { get; set; } = remainingFiles;
        public ConcurrentDictionary<string, string> CompletedHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Flushed { get; set; }
        public bool FlushFailed { get; set; }
        public bool HasSnapshot { get; set; }
        public bool HadPreExistingManifest { get; set; }
        public byte[]? PreExistingBytes { get; set; }
        public FileAttributes PreExistingAttributes { get; set; }
    }

    private readonly Dictionary<string, DirectoryState> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _flushLock = new();
    private readonly bool _makeHidden;
    private bool _suppressFlushing;
    private int _completedFolderCount;
    private int _flushedFolderCount;
    private int _createdNewManifestCount;
    private int _totalCompletedFiles;

    /// <summary>
    /// Initializes a new tracker for the set of files scheduled to be hashed in a Create/Update run.
    /// </summary>
    /// <param name="filePathsToHash">Full paths of all files queued for hashing.</param>
    /// <param name="makeHidden">Whether newly written <c>.sha256</c> files should be marked <see cref="FileAttributes.Hidden"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="filePathsToHash"/> is <see langword="null"/>.</exception>
    public CreateRunTracker(IEnumerable<string> filePathsToHash, bool makeHidden)
    {
        ArgumentNullException.ThrowIfNull(filePathsToHash);
        _makeHidden = makeHidden;

        foreach (var group in filePathsToHash.GroupBy(GetDirectoryKey, StringComparer.OrdinalIgnoreCase))
        {
            string dirPath = group.Key;
            string sha256FileName = Path.GetPathRoot(dirPath) == dirPath
                ? ".sha256"
                : Path.GetFileName(dirPath) + ".sha256";
            string sha256FilePath = Path.Combine(dirPath, sha256FileName);
            _directories[dirPath] = new DirectoryState(dirPath, sha256FilePath, group.Count());
        }
    }

    /// <summary>Gets the number of folders whose scheduled files have all finished (succeeded or failed).</summary>
    public int CompletedFolderCount => Volatile.Read(ref _completedFolderCount);

    /// <summary>Gets the number of folders whose <c>.sha256</c> manifest has been written to disk during this run.</summary>
    public int FlushedFolderCount => Volatile.Read(ref _flushedFolderCount);

    /// <summary>Gets the number of brand-new <c>.sha256</c> manifest files created on disk during this run (excluding updates to pre-existing manifests).</summary>
    public int CreatedNewManifestCount => Volatile.Read(ref _createdNewManifestCount);

    /// <summary>Gets the total number of files successfully hashed and recorded in this run.</summary>
    public int TotalCompletedFiles => Volatile.Read(ref _totalCompletedFiles);

    /// <summary>
    /// Controls whether completing a folder automatically flushes its <c>.sha256</c> file immediately.
    /// Used to prevent races while the Cancel dialog is open or after the user chooses to discard progress.
    /// </summary>
    /// <param name="suppress"><see langword="true"/> to hold flushes; <see langword="false"/> to allow automatic flushing.</param>
    public void SetSuppressFlushing(bool suppress)
    {
        lock (_flushLock)
        {
            _suppressFlushing = suppress;
        }
    }

    /// <summary>
    /// Records a successfully hashed file and immediately flushes its folder's <c>.sha256</c> file
    /// if that was the folder's final scheduled file (unless flushing is currently suppressed).
    /// </summary>
    /// <param name="fullPath">Full path of the hashed file.</param>
    /// <param name="hash">Calculated lowercase SHA-256 hex digest.</param>
    /// <param name="errorBag">Thread-safe bag collecting any manifest write errors.</param>
    public void RecordFileHashed(string fullPath, string hash, ConcurrentBag<string> errorBag)
    {
        ArgumentNullException.ThrowIfNull(errorBag);
        string dirKey = GetDirectoryKey(fullPath);
        if (!_directories.TryGetValue(dirKey, out DirectoryState? dirState))
        {
            return;
        }

        dirState.CompletedHashes[Path.GetFileName(fullPath)] = hash;
        Interlocked.Increment(ref _totalCompletedFiles);
        MarkFileProcessed(dirState, errorBag);
    }

    /// <summary>
    /// Marks a scheduled file as finished without a hash (due to a read/access error) so that
    /// one unreadable file never prevents the remaining completed files in that folder from flushing.
    /// </summary>
    /// <param name="fullPath">Full path of the failed file.</param>
    /// <param name="errorBag">Thread-safe bag collecting any manifest write errors.</param>
    public void RecordFileFailed(string fullPath, ConcurrentBag<string> errorBag)
    {
        ArgumentNullException.ThrowIfNull(errorBag);
        string dirKey = GetDirectoryKey(fullPath);
        if (!_directories.TryGetValue(dirKey, out DirectoryState? dirState))
        {
            return;
        }

        MarkFileProcessed(dirState, errorBag);
    }

    /// <summary>
    /// Re-enables automatic flushing and immediately writes any folders that finished while
    /// flushing was suppressed (for example, while the Cancel dialog was open before choosing Keep Running).
    /// </summary>
    /// <param name="errorBag">Thread-safe bag collecting any manifest write errors.</param>
    public void FlushCompletedPendingDirectories(ConcurrentBag<string> errorBag)
    {
        ArgumentNullException.ThrowIfNull(errorBag);
        lock (_flushLock)
        {
            _suppressFlushing = false;
            foreach (DirectoryState dirState in _directories.Values)
            {
                if (dirState.RemainingFiles == 0 && !dirState.Flushed && !dirState.FlushFailed && !dirState.CompletedHashes.IsEmpty)
                {
                    FlushDirectoryLocked(dirState, errorBag);
                }
            }
        }
    }

    /// <summary>
    /// Re-enables flushing and writes all remaining directories that have at least one completed hash,
    /// including partially completed folders when stopping with Save enabled.
    /// </summary>
    /// <param name="errorBag">Thread-safe bag collecting any manifest write errors.</param>
    /// <returns>The total number of folders flushed to disk across the entire run.</returns>
    public int FlushAllPendingDirectories(ConcurrentBag<string> errorBag)
    {
        ArgumentNullException.ThrowIfNull(errorBag);
        lock (_flushLock)
        {
            _suppressFlushing = false;
            foreach (DirectoryState dirState in _directories.Values)
            {
                if (!dirState.Flushed && !dirState.FlushFailed && !dirState.CompletedHashes.IsEmpty)
                {
                    FlushDirectoryLocked(dirState, errorBag);
                }
            }

            return _flushedFolderCount;
        }
    }

    /// <summary>
    /// Discards all disk changes made by this run: deletes brand-new <c>.sha256</c> files created
    /// during the run and restores pre-existing <c>.sha256</c> files byte-for-byte with their original attributes.
    /// </summary>
    /// <param name="errorBag">Thread-safe bag collecting any rollback errors.</param>
    /// <returns>A tuple containing the number of newly created files deleted and pre-existing files restored.</returns>
    public (int DeletedCount, int RestoredCount) RevertAllFlushedDirectories(ConcurrentBag<string> errorBag)
    {
        ArgumentNullException.ThrowIfNull(errorBag);
        int deletedCount = 0;
        int restoredCount = 0;

        lock (_flushLock)
        {
            _suppressFlushing = true;
            foreach (DirectoryState dirState in _directories.Values)
            {
                if (!dirState.Flushed)
                {
                    continue;
                }

                try
                {
                    if (File.Exists(dirState.Sha256FilePath))
                    {
                        File.SetAttributes(
                            dirState.Sha256FilePath,
                            File.GetAttributes(dirState.Sha256FilePath) & ~FileAttributes.ReadOnly & ~FileAttributes.Hidden);
                    }

                    if (!dirState.HadPreExistingManifest)
                    {
                        if (File.Exists(dirState.Sha256FilePath))
                        {
                            File.Delete(dirState.Sha256FilePath);
                            deletedCount++;
                        }
                    }
                    else if (dirState.PreExistingBytes != null)
                    {
                        File.WriteAllBytes(dirState.Sha256FilePath, dirState.PreExistingBytes);
                        File.SetAttributes(dirState.Sha256FilePath, dirState.PreExistingAttributes);
                        restoredCount++;
                    }

                    dirState.Flushed = false;
                }
                catch (Exception ex)
                {
                    errorBag.Add($"Error reverting {dirState.Sha256FilePath}: {ex.Message}");
                }
            }

            _flushedFolderCount = 0;
            _createdNewManifestCount = 0;
        }

        return (deletedCount, restoredCount);
    }

    private void MarkFileProcessed(DirectoryState dirState, ConcurrentBag<string> errorBag)
    {
        lock (_flushLock)
        {
            if (dirState.RemainingFiles > 0)
            {
                dirState.RemainingFiles--;
            }

            if (dirState.RemainingFiles == 0)
            {
                _completedFolderCount++;
                if (!_suppressFlushing && !dirState.Flushed && !dirState.FlushFailed && !dirState.CompletedHashes.IsEmpty)
                {
                    FlushDirectoryLocked(dirState, errorBag);
                }
            }
        }
    }

    private void FlushDirectoryLocked(DirectoryState dirState, ConcurrentBag<string> errorBag)
    {
        try
        {
            // 1. Capture the original manifest bytes and attributes once before modifying disk so Discard can roll back losslessly.
            if (!dirState.HasSnapshot)
            {
                dirState.HasSnapshot = true;
                if (File.Exists(dirState.Sha256FilePath))
                {
                    dirState.HadPreExistingManifest = true;
                    dirState.PreExistingBytes = File.ReadAllBytes(dirState.Sha256FilePath);
                    dirState.PreExistingAttributes = File.GetAttributes(dirState.Sha256FilePath);
                }
            }

            // 2. Merge newly computed hashes into any existing manifest entries so unchecked files remain intact.
            Dictionary<string, Sha256Entry> shaEntries = Sha256Manifest.ReadFile(dirState.Sha256FilePath);
            foreach (var kvp in dirState.CompletedHashes)
            {
                shaEntries[kvp.Key] = new Sha256Entry(kvp.Value, kvp.Key);
            }

            // 3. Clear ReadOnly/Hidden before overwriting, write standard UTF-8 (no BOM, LF), and apply requested Hidden flag.
            if (File.Exists(dirState.Sha256FilePath))
            {
                File.SetAttributes(
                    dirState.Sha256FilePath,
                    File.GetAttributes(dirState.Sha256FilePath) & ~FileAttributes.ReadOnly & ~FileAttributes.Hidden);
            }

            Sha256Manifest.WriteFile(dirState.Sha256FilePath, [.. shaEntries.Values]);

            if (_makeHidden)
            {
                File.SetAttributes(
                    dirState.Sha256FilePath,
                    File.GetAttributes(dirState.Sha256FilePath) | FileAttributes.Hidden);
            }

            dirState.Flushed = true;
            _flushedFolderCount++;
            if (!dirState.HadPreExistingManifest)
            {
                _createdNewManifestCount++;
            }
        }
        catch (Exception ex)
        {
            // Mark the failure so FlushCompletedPendingDirectories and end-of-run FlushAllPendingDirectories do not retry and log duplicate errors.
            dirState.FlushFailed = true;
            errorBag.Add($"Error writing {dirState.Sha256FilePath}: {ex.Message}");
        }
    }

    private static string GetDirectoryKey(string filePath)
    {
        return Path.GetDirectoryName(filePath) ?? Path.GetPathRoot(filePath)!;
    }
}
