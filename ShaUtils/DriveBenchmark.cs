using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace ShaUtils;

/// <summary>
/// Broad storage media classification inferred from Windows storage property queries.
/// </summary>
public enum DriveMediaCategory
{
    Unknown = 0,
    Hdd = 1,
    SataSsd = 2,
    NvmeSsd = 3,
    UsbDrive = 4,
    NetworkDrive = 5
}

/// <summary>
/// Summarizes OS-reported storage characteristics and the suggested default thread count for a drive.
/// </summary>
/// <param name="Category">Classified media category.</param>
/// <param name="Description">Human-readable description for status log output.</param>
/// <param name="SuggestedThreads">Default hashing thread count clamped to <c>[1, systemMaxThreads]</c>.</param>
/// <param name="IncursSeekPenalty"><see langword="true"/> for rotational media, <see langword="false"/> for solid-state/no-seek-penalty media, or <see langword="null"/> if unavailable.</param>
/// <param name="BusTypeName">Human-readable storage bus type reported by Windows.</param>
public sealed record DriveStorageInfo(
    DriveMediaCategory Category,
    string Description,
    int SuggestedThreads,
    bool? IncursSeekPenalty,
    string BusTypeName);

/// <summary>
/// Records the measured throughput for a single concurrency level during a drive benchmark.
/// </summary>
/// <param name="Threads">Number of concurrent worker threads tested.</param>
/// <param name="BytesPerSecond">Aggregate SHA-256 read and hash throughput in bytes per second.</param>
/// <param name="BytesProcessed">Total bytes read and hashed during this step.</param>
/// <param name="Elapsed">Actual wall-clock duration of this step.</param>
public sealed record BenchmarkStepResult(
    int Threads,
    double BytesPerSecond,
    long BytesProcessed,
    TimeSpan Elapsed);

/// <summary>
/// Summarizes the outcome of a full read-only drive thread-scaling benchmark.
/// </summary>
/// <param name="RecommendedThreads">Optimal thread count selected (lowest thread count achieving at least 95% of peak speed).</param>
/// <param name="PeakBytesPerSecond">Highest aggregate throughput observed across all tested steps.</param>
/// <param name="Steps">Ordered list of all completed benchmark steps.</param>
/// <param name="StopReason">Human-readable reason the benchmark terminated.</param>
/// <param name="UsedCacheBypass"><see langword="true"/> if unbuffered (<c>FILE_FLAG_NO_BUFFERING</c>) reads were used throughout; <see langword="false"/> if OS fallback buffering was required.</param>
/// <param name="SampleFileCount">Number of existing readable files sampled on the drive.</param>
/// <param name="TimestampUtc">UTC timestamp when the benchmark finished.</param>
public sealed record DriveBenchmarkResult(
    int RecommendedThreads,
    double PeakBytesPerSecond,
    IReadOnlyList<BenchmarkStepResult> Steps,
    string StopReason,
    bool UsedCacheBypass,
    int SampleFileCount,
    DateTime TimestampUtc);

/// <summary>
/// Persisted per-volume benchmark record stored in <c>%LocalAppData%\ShaUtils\drive_benchmarks.json</c>.
/// </summary>
/// <param name="RecommendedThreads">Optimal thread count recorded by the benchmark.</param>
/// <param name="PeakBytesPerSecond">Peak throughput measured in bytes per second.</param>
/// <param name="MediaDescription">Detected drive description at benchmark time.</param>
/// <param name="TimestampUtc">UTC timestamp when the benchmark was saved.</param>
public sealed record SavedDriveBenchmark(
    int RecommendedThreads,
    double PeakBytesPerSecond,
    string MediaDescription,
    DateTime TimestampUtc);

/// <summary>
/// Provides instant OS storage media detection (via <c>IOCTL_STORAGE_QUERY_PROPERTY</c>),
/// persistent per-volume benchmark storage, and a read-only cache-bypassing multi-file SHA-256
/// thread-scaling benchmark.
/// </summary>
public static partial class DriveBenchmark
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint PropertyStandardQuery = 0;
    private const uint StorageDevicePropertyId = 0;
    private const uint StorageDeviceSeekPenaltyPropertyId = 7;

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagNoBuffering = 0x20000000;
    private const uint FileFlagSequentialScan = 0x08000000;

    private const uint BusTypeScsi = 1;
    private const uint BusTypeAta = 3;
    private const uint BusTypeUsb = 7;
    private const uint BusTypeRaid = 8;
    private const uint BusTypeSas = 10;
    private const uint BusTypeSata = 11;
    private const uint BusTypeSd = 12;
    private const uint BusTypeMmc = 13;
    private const uint BusTypeVirtual = 14;
    private const uint BusTypeFileBackedVirtual = 15;
    private const uint BusTypeSpaces = 16;
    private const uint BusTypeNvme = 17;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorHandleEof = 38;

    // Windows cloud Files On-Demand placeholder flags: FILE_ATTRIBUTE_OFFLINE | RECALL_ON_OPEN | RECALL_ON_DATA_ACCESS.
    private const FileAttributes CloudPlaceholderAttributes =
        FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    // Attributes that cause misleading buffered/compressed/cloud reads or invalid sector-aligned probing.
    private const FileAttributes ExcludedSampleAttributes =
        FileAttributes.ReparsePoint | FileAttributes.Compressed | FileAttributes.Encrypted | CloudPlaceholderAttributes;

    private const int AlignmentBytes = 4096;
    private const int BufferSizeBytes = 64 * 1024;
    private const int MaxSampleFiles = 32;
    private const long LargeMinFileSizeBytes = 8L * 1024 * 1024;   // 8 MB
    private const long PreferredMinFileSizeBytes = 1024 * 1024;     // 1 MB
    private const long SecondaryMinFileSizeBytes = 64 * 1024;       // 64 KB
    private const long SliceChunkBytes = 8L * 1024 * 1024;          // 8 MB (aligned to 4096)
    private const int MaxSlicesPerFile = 16;
    private const int MaxVisitedDirectories = 1500;
    private const int MaxScanDurationMs = 2000;
    private const int MinStepDurationMs = 950;
    private const int MaxStepDurationMs = 3000;
    private const long MinBytesForShortStep = 4 * 1024 * 1024;      // 4 MB

    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ShaUtils");

    private static readonly string BenchmarksFilePath = Path.Combine(SettingsDirectory, "drive_benchmarks.json");

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        public uint AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceSeekPenaltyDescriptor
    {
        public uint Version;
        public uint Size;
        public byte IncursSeekPenalty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlappedOffset
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr EventHandle;
    }

    private sealed record FileSlice(string FilePath, long FileLength, long StartOffset, long EndOffset);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ReadFile(
        SafeFileHandle hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        NativeOverlappedOffset* lpOverlapped);

    private static bool IsTransientFileAccessError(int win32Error) =>
        win32Error is ErrorFileNotFound or ErrorPathNotFound or ErrorAccessDenied or ErrorSharingViolation or ErrorLockViolation;

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        void* lpInBuffer,
        uint nInBufferSize,
        void* lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        char* lpszVolumeName,
        uint cchBufferLength);

    /// <summary>
    /// Detects the underlying storage media type and bus for <paramref name="drive"/> without performing disk I/O
    /// or requiring administrator privileges.
    /// </summary>
    /// <param name="drive">The drive to inspect.</param>
    /// <param name="systemMaxThreads">Upper bound for the returned suggested thread count.</param>
    /// <returns>A <see cref="DriveStorageInfo"/> describing the drive and its recommended default threads.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="drive"/> is <see langword="null"/>.</exception>
    public static DriveStorageInfo DetectDriveStorage(DriveInfo drive, int systemMaxThreads)
    {
        ArgumentNullException.ThrowIfNull(drive);
        int maxThreads = Math.Max(1, systemMaxThreads);

        // 1. Handle non-local or special drive types that cannot be meaningfully queried via storage IOCTLs.
        if (drive.DriveType == DriveType.Network)
        {
            return new DriveStorageInfo(DriveMediaCategory.NetworkDrive, "Network drive", Math.Min(2, maxThreads), null, "Network");
        }

        if (drive.DriveType == DriveType.CDRom)
        {
            return new DriveStorageInfo(DriveMediaCategory.Unknown, "Optical drive", 1, true, "Optical");
        }

        if (drive.DriveType == DriveType.Ram)
        {
            return new DriveStorageInfo(DriveMediaCategory.NvmeSsd, "RAM disk", maxThreads, false, "RAM");
        }

        // 2. Open a metadata-only handle (dwDesiredAccess = 0) so queries work without elevation.
        string letter = drive.Name.TrimEnd('\\', '/');
        bool? incursSeekPenalty = null;
        uint busType = 0;

        if (letter.Length == 2 && letter[1] == ':')
        {
            string volumePath = $@"\\.\{letter}";
            using SafeFileHandle handle = CreateFileW(
                volumePath,
                0,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (!handle.IsInvalid)
            {
                incursSeekPenalty = QuerySeekPenalty(handle);
                busType = QueryBusType(handle);
            }
        }

        string busName = GetBusTypeName(busType);

        // 3. Classify using seek penalty first (most direct indicator of spinning platters), then bus type.
        if (incursSeekPenalty == true)
        {
            string desc = busType == BusTypeUsb ? "USB HDD (rotational)" : "HDD (rotational)";
            return new DriveStorageInfo(DriveMediaCategory.Hdd, desc, 1, true, busName);
        }

        if (busType == BusTypeNvme)
        {
            return new DriveStorageInfo(DriveMediaCategory.NvmeSsd, "NVMe SSD", maxThreads, incursSeekPenalty, busName);
        }

        if (busType is BusTypeSata or BusTypeSas or BusTypeAta && incursSeekPenalty == false)
        {
            return new DriveStorageInfo(DriveMediaCategory.SataSsd, "SATA/SAS SSD", Math.Min(6, maxThreads), false, busName);
        }

        if (busType == BusTypeUsb)
        {
            // Cheap USB-to-SATA bridges often hide rotational media behind BusTypeUsb; keep the default conservative.
            return new DriveStorageInfo(DriveMediaCategory.UsbDrive, "USB drive", Math.Min(2, maxThreads), incursSeekPenalty, busName);
        }

        return incursSeekPenalty == false
            ? new DriveStorageInfo(DriveMediaCategory.SataSsd, "SSD / virtual storage", Math.Min(6, maxThreads), false, busName)
            : new DriveStorageInfo(DriveMediaCategory.Unknown, $"{drive.DriveType} drive", Math.Min(2, maxThreads), null, busName);
    }

    /// <summary>
    /// Resolves a persistent identifier for a volume using its Windows Volume GUID when available,
    /// falling back to the normalized root path for network shares or unmounted paths.
    /// </summary>
    /// <param name="driveRoot">Drive root path such as <c>C:\</c> or <c>Z:\</c>.</param>
    /// <returns>A stable volume key suitable for indexing persisted benchmarks.</returns>
    public static unsafe string GetVolumeKey(string driveRoot)
    {
        string normalizedRoot = driveRoot.TrimEnd('\\', '/') + @"\";
        char* buffer = stackalloc char[128];
        if (GetVolumeNameForVolumeMountPointW(normalizedRoot, buffer, 128))
        {
            string guid = new(buffer);
            if (!string.IsNullOrWhiteSpace(guid))
            {
                return guid.Trim();
            }
        }

        return driveRoot.TrimEnd('\\', '/').ToUpperInvariant();
    }

    /// <summary>
    /// Attempts to load a previously saved benchmark result for the specified drive.
    /// </summary>
    /// <param name="driveRoot">Drive root path (e.g., <c>E:\</c>).</param>
    /// <param name="saved">When this method returns <see langword="true"/>, contains the saved benchmark record.</param>
    /// <returns><see langword="true"/> if a saved record exists for the volume; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetSavedBenchmark(string driveRoot, [NotNullWhen(true)] out SavedDriveBenchmark? saved)
    {
        saved = null;
        try
        {
            var store = LoadSavedBenchmarks();
            string key = GetVolumeKey(driveRoot);
            return store.TryGetValue(key, out saved);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Persists a benchmark result for <paramref name="driveRoot"/> in <c>%LocalAppData%\ShaUtils\drive_benchmarks.json</c>.
    /// </summary>
    /// <param name="driveRoot">Drive root path that was benchmarked.</param>
    /// <param name="storageInfo">Detected OS storage info recorded alongside the benchmark.</param>
    /// <param name="result">Completed benchmark result to persist.</param>
    public static void SaveBenchmarkResult(string driveRoot, DriveStorageInfo storageInfo, DriveBenchmarkResult result)
    {
        ArgumentNullException.ThrowIfNull(storageInfo);
        ArgumentNullException.ThrowIfNull(result);

        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            var store = LoadSavedBenchmarks();
            string key = GetVolumeKey(driveRoot);
            store[key] = new SavedDriveBenchmark(
                result.RecommendedThreads,
                result.PeakBytesPerSecond,
                storageInfo.Description,
                result.TimestampUtc);

            string json = JsonSerializer.Serialize(store, SerializerOptions);
            File.WriteAllText(BenchmarksFilePath, json);
        }
        catch
        {
            // Ignore persistence failures so benchmarking still updates the active session cleanly.
        }
    }

    /// <summary>
    /// Generates the coarse power-of-2 thread-count bracket covering the full range up to <paramref name="maxThreads"/>
    /// (for example, <c>1, 2, 4, 8, 16, 30</c> for a 30-thread system).
    /// </summary>
    /// <param name="maxThreads">Maximum allowed thread count (must be at least 1).</param>
    /// <returns>An ascending list of distinct thread counts spanning <c>1</c> through <paramref name="maxThreads"/>.</returns>
    public static IReadOnlyList<int> BuildThreadSequence(int maxThreads)
    {
        int clampedMax = Math.Max(1, maxThreads);
        List<int> sequence = [];

        for (int t = 1; t < clampedMax; t *= 2)
        {
            sequence.Add(t);
        }

        if (sequence.Count == 0 || sequence[^1] != clampedMax)
        {
            sequence.Add(clampedMax);
        }

        return sequence;
    }

    /// <summary>
    /// Evaluates whether the coarse benchmark sweep should terminate early due to genuine thrashing or
    /// sustained consecutive slowdowns while ignoring single-step dips above the thrashing threshold.
    /// </summary>
    /// <param name="steps">Completed benchmark steps in order of execution.</param>
    /// <param name="reason">When returning <see langword="true"/>, describes why probing stopped.</param>
    /// <returns><see langword="true"/> if further coarse steps should be skipped; otherwise, <see langword="false"/>.</returns>
    public static bool ShouldStopEarly(IReadOnlyList<BenchmarkStepResult> steps, out string reason)
    {
        ArgumentNullException.ThrowIfNull(steps);
        reason = string.Empty;

        if (steps.Count < 2)
        {
            return false;
        }

        double bestSpeed = steps.Max(s => s.BytesPerSecond);
        BenchmarkStepResult current = steps[^1];
        BenchmarkStepResult previous = steps[^2];

        // 1. Stop immediately on classic HDD thrashing when 2 threads drop sharply below single-threaded speed.
        if (steps.Count == 2 && current.BytesPerSecond < steps[0].BytesPerSecond * 0.85)
        {
            reason = "slowdown detected (>15% drop at 2 threads)";
            return true;
        }

        // 2. Stop at 4+ threads when throughput collapses severely below peak and is still declining.
        if (steps.Count >= 3 &&
            bestSpeed > 0 &&
            current.BytesPerSecond < bestSpeed * 0.75 &&
            current.BytesPerSecond < previous.BytesPerSecond)
        {
            reason = "severe slowdown detected (>25% below peak)";
            return true;
        }

        // 3. Stop only after two consecutive meaningful drops (>3% each) so a single noisy sample never cuts off higher threads.
        if (steps.Count >= 3 &&
            current.BytesPerSecond < previous.BytesPerSecond * 0.97 &&
            previous.BytesPerSecond < steps[^3].BytesPerSecond * 0.97)
        {
            reason = "two consecutive speed decreases";
            return true;
        }

        return false;
    }

    private static string FormatThreadLabel(int threads) => threads == 1 ? "1 thread" : $"{threads} threads";

    /// <summary>
    /// Finds the nearest tested steps immediately below and above <paramref name="centerThreads"/>.
    /// </summary>
    private static (BenchmarkStepResult? Left, BenchmarkStepResult? Right) GetBracketNeighbors(
        IReadOnlyList<BenchmarkStepResult> steps,
        int centerThreads)
    {
        BenchmarkStepResult? left = null;
        BenchmarkStepResult? right = null;

        foreach (BenchmarkStepResult step in steps)
        {
            if (step.Threads < centerThreads && (left == null || step.Threads > left.Threads))
            {
                left = step;
            }
            else if (step.Threads > centerThreads && (right == null || step.Threads < right.Threads))
            {
                right = step;
            }
        }

        return (left, right);
    }

    /// <summary>
    /// Selects the lowest thread count that achieves at least 95% of the peak measured throughput.
    /// </summary>
    /// <param name="steps">Completed benchmark steps.</param>
    /// <returns>The recommended thread count, or <c>1</c> if <paramref name="steps"/> is empty.</returns>
    public static int SelectOptimalThreadCount(IReadOnlyList<BenchmarkStepResult> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0)
        {
            return 1;
        }

        double peak = steps.Max(s => s.BytesPerSecond);
        double threshold = peak * 0.95;

        return steps
            .Where(s => s.BytesPerSecond >= threshold)
            .OrderBy(s => s.Threads)
            .First()
            .Threads;
    }

    /// <summary>
    /// Runs a read-only, cache-bypassing multi-file SHA-256 thread-scaling benchmark on <paramref name="driveRoot"/>.
    /// </summary>
    /// <param name="driveRoot">Root directory of the drive to benchmark (e.g., <c>E:\</c>).</param>
    /// <param name="maxThreads">Maximum concurrency level to test.</param>
    /// <param name="preferredRoots">Optional checked folders on the drive to sample files from first.</param>
    /// <param name="excludedFolderNames">Directory names to skip during discovery.</param>
    /// <param name="excludedFileNames">File names to skip during discovery.</param>
    /// <param name="progress">Optional progress reporter receiving human-readable log lines after each step.</param>
    /// <param name="cancellationToken">Token used to cancel discovery or benchmarking immediately.</param>
    /// <param name="requiredThreadCount">
    /// Optional thread count guaranteed to be measured even if omitted by the sweep sequence or skipped by early stopping.
    /// When supplied, the extra measurement participates in peak speed and optimal thread selection.
    /// </param>
    /// <param name="phaseProgress">Optional progress reporter receiving concise live phase updates for modal waiting UI.</param>
    /// <returns>
    /// A <see cref="DriveBenchmarkResult"/> describing the measured steps and optimal thread count,
    /// or <see langword="null"/> if no readable non-empty files were found on the drive.
    /// </returns>
    public static async Task<DriveBenchmarkResult?> RunBenchmarkAsync(
        string driveRoot,
        int maxThreads,
        IEnumerable<string>? preferredRoots,
        IReadOnlySet<string> excludedFolderNames,
        IReadOnlySet<string> excludedFileNames,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        int? requiredThreadCount = null,
        IProgress<string>? phaseProgress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driveRoot);
        ArgumentNullException.ThrowIfNull(excludedFolderNames);
        ArgumentNullException.ThrowIfNull(excludedFileNames);

        int clampedMax = Math.Max(1, maxThreads);

        // 1. Discover a read-only sample pool of existing files without creating any temp files on disk.
        phaseProgress?.Report("Sampling readable files...");
        List<(string Path, long Length)> sampleFiles = await Task.Run(
            () => DiscoverSampleFiles(driveRoot, preferredRoots, excludedFolderNames, excludedFileNames, cancellationToken),
            cancellationToken);

        if (sampleFiles.Count == 0)
        {
            return null;
        }

        IReadOnlyList<int> sequence = BuildThreadSequence(clampedMax);
        List<FileSlice> slices = BuildWorkSlices(sampleFiles, sequence[^1]);
        progress?.Report($"Sampled {sampleFiles.Count} existing file(s) ({slices.Count} read slice(s)) for read-only benchmarking.");

        List<BenchmarkStepResult> steps = [];
        double peakSpeed = 0;
        bool usedCacheBypassAll = true;
        bool warnedFallback = false;
        string stopReason = "coarse-to-fine search completed";
        int sliceOffset = 0;

        async Task<string> RunAndRecordStepAsync(int threads, string phaseLabel, bool deferLog = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string threadLabel = FormatThreadLabel(threads);
            phaseProgress?.Report(phaseLabel);

            (BenchmarkStepResult stepResult, bool stepUsedCacheBypass, int slicesConsumed) = await RunSingleStepAsync(
                slices,
                threads,
                sliceOffset,
                cancellationToken);

            sliceOffset = (sliceOffset + Math.Max(threads, slicesConsumed)) % slices.Count;
            steps.Add(stepResult);

            if (!stepUsedCacheBypass)
            {
                usedCacheBypassAll = false;
                if (!warnedFallback)
                {
                    warnedFallback = true;
                    progress?.Report("Note: unbuffered reads (FILE_FLAG_NO_BUFFERING) were unavailable on this volume; falling back to sequential buffered reads.");
                }
            }

            double mbPerSec = stepResult.BytesPerSecond / (1024.0 * 1024.0);
            string deltaNote = string.Empty;

            if (peakSpeed > 0)
            {
                double pctVsPeak = (stepResult.BytesPerSecond - peakSpeed) / peakSpeed * 100.0;
                deltaNote = $" ({pctVsPeak:+0.0;-0.0;0.0}% vs peak)";
            }

            if (stepResult.BytesPerSecond > peakSpeed)
            {
                peakSpeed = stepResult.BytesPerSecond;
            }

            string logLine = $"Benchmark [{threadLabel}]: {mbPerSec:F1} MB/s{deltaNote}";
            if (!deferLog)
            {
                progress?.Report(logLine);
            }

            return logLine;
        }

        // 2. Phase 1: Coarse power-of-2 bracket covering 1..maxThreads (with fast HDD bailout if 2 threads thrash).
        bool stoppedEarlyForThrashing = false;
        for (int i = 0; i < sequence.Count; i++)
        {
            int threads = sequence[i];
            string logLine = await RunAndRecordStepAsync(threads, $"Testing {FormatThreadLabel(threads)}...", deferLog: true);

            if (ShouldStopEarly(steps, out string earlyReason))
            {
                stoppedEarlyForThrashing = true;
                stopReason = earlyReason;
                progress?.Report($"{logLine} — {earlyReason}, stopping.");
                break;
            }

            progress?.Report(logLine);
        }

        bool stoppedAtTwoThreads = stoppedEarlyForThrashing && steps.Count <= 2;

        // 3. Phase 2: Divide-and-conquer bisection zoom around the winning coarse bracket point.
        if (!stoppedAtTwoThreads && clampedMax > 2)
        {
            int center = SelectOptimalThreadCount(steps);
            (BenchmarkStepResult? left, BenchmarkStepResult? right) = GetBracketNeighbors(steps, center);

            if (left != null && center - left.Threads >= 2)
            {
                int midLeft = (left.Threads + center) / 2;
                if (!steps.Any(s => s.Threads == midLeft))
                {
                    await RunAndRecordStepAsync(midLeft, $"Refining: testing {FormatThreadLabel(midLeft)}...");
                }
            }

            if (right != null && right.Threads - center >= 2)
            {
                int midRight = (center + right.Threads) / 2;
                if (!steps.Any(s => s.Threads == midRight))
                {
                    await RunAndRecordStepAsync(midRight, $"Refining: testing {FormatThreadLabel(midRight)}...");
                }
            }

            // Perform at most one additional midpoint check when refinement shifted the winner or a wide neighbor is close.
            int refinedCenter = SelectOptimalThreadCount(steps);
            BenchmarkStepResult? refinedCenterStep = steps.FirstOrDefault(s => s.Threads == refinedCenter);
            (BenchmarkStepResult? left2, BenchmarkStepResult? right2) = GetBracketNeighbors(steps, refinedCenter);

            List<(BenchmarkStepResult Neighbor, int Gap)> eligibleSides = [];
            if (left2 != null && refinedCenter - left2.Threads >= 4)
            {
                eligibleSides.Add((left2, refinedCenter - left2.Threads));
            }
            if (right2 != null && right2.Threads - refinedCenter >= 4)
            {
                eligibleSides.Add((right2, right2.Threads - refinedCenter));
            }

            if (eligibleSides.Count > 0)
            {
                (BenchmarkStepResult bestNeighbor, _) = eligibleSides
                    .OrderByDescending(side => side.Neighbor.BytesPerSecond)
                    .ThenByDescending(side => side.Gap)
                    .First();

                bool neighborIsClose = refinedCenterStep != null
                    && refinedCenterStep.BytesPerSecond > 0
                    && bestNeighbor.BytesPerSecond >= refinedCenterStep.BytesPerSecond * 0.90;

                if (refinedCenter != center || neighborIsClose)
                {
                    int mid = (refinedCenter + bestNeighbor.Threads) / 2;
                    if (!steps.Any(s => s.Threads == mid))
                    {
                        await RunAndRecordStepAsync(mid, $"Refining: testing {FormatThreadLabel(mid)}...");
                    }
                }
            }

            if (!stoppedEarlyForThrashing)
            {
                stopReason = "coarse-to-fine search completed";
            }
        }

        // 4. Phase 3: Measure the user's explicitly requested thread count on the same sample pool if search skipped it.
        int? extraTestedThreads = null;
        string? extraTestedLabel = null;
        if (requiredThreadCount.HasValue)
        {
            int targetThreads = Math.Clamp(requiredThreadCount.Value, 1, clampedMax);
            if (!steps.Any(s => s.Threads == targetThreads))
            {
                string targetLabel = FormatThreadLabel(targetThreads);
                await RunAndRecordStepAsync(targetThreads, $"Testing {targetLabel} (selected)...");
                extraTestedThreads = targetThreads;
                extraTestedLabel = targetLabel;
            }
        }

        // 5. Phase 4: Pick the lowest thread count that stays within 95% of peak measured throughput across all tested steps.
        int recommendedThreads = SelectOptimalThreadCount(steps);
        if (extraTestedThreads.HasValue && recommendedThreads == extraTestedThreads.Value && extraTestedLabel != null)
        {
            stopReason = $"selected {extraTestedLabel} outperformed search";
        }

        return new DriveBenchmarkResult(
            recommendedThreads,
            peakSpeed,
            steps,
            stopReason,
            usedCacheBypassAll,
            sampleFiles.Count,
            DateTime.UtcNow);
    }

    private static unsafe bool? QuerySeekPenalty(SafeFileHandle handle)
    {
        StoragePropertyQuery query = new()
        {
            PropertyId = StorageDeviceSeekPenaltyPropertyId,
            QueryType = PropertyStandardQuery
        };
        DeviceSeekPenaltyDescriptor descriptor = default;

        bool ok = DeviceIoControl(
            handle,
            IoctlStorageQueryProperty,
            &query,
            (uint)sizeof(StoragePropertyQuery),
            &descriptor,
            (uint)sizeof(DeviceSeekPenaltyDescriptor),
            out uint bytesReturned,
            IntPtr.Zero);

        return ok && bytesReturned >= 9 ? descriptor.IncursSeekPenalty != 0 : null;
    }

    private static unsafe uint QueryBusType(SafeFileHandle handle)
    {
        StoragePropertyQuery query = new()
        {
            PropertyId = StorageDevicePropertyId,
            QueryType = PropertyStandardQuery
        };
        byte* outBuffer = stackalloc byte[1024];

        bool ok = DeviceIoControl(
            handle,
            IoctlStorageQueryProperty,
            &query,
            (uint)sizeof(StoragePropertyQuery),
            outBuffer,
            1024,
            out uint bytesReturned,
            IntPtr.Zero);

        // STORAGE_DEVICE_DESCRIPTOR.BusType is a 4-byte enum at byte offset 28.
        return ok && bytesReturned >= 32
            ? BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(outBuffer + 28, 4))
            : 0;
    }

    private static string GetBusTypeName(uint busType) => busType switch
    {
        BusTypeScsi => "SCSI",
        BusTypeAta => "ATA",
        BusTypeUsb => "USB",
        BusTypeRaid => "RAID",
        BusTypeSas => "SAS",
        BusTypeSata => "SATA",
        BusTypeSd => "SD",
        BusTypeMmc => "MMC",
        BusTypeVirtual => "Virtual",
        BusTypeFileBackedVirtual => "Virtual Disk",
        BusTypeSpaces => "Storage Spaces",
        BusTypeNvme => "NVMe",
        _ => "Unknown"
    };

    private static Dictionary<string, SavedDriveBenchmark> LoadSavedBenchmarks()
    {
        if (!File.Exists(BenchmarksFilePath))
        {
            return new Dictionary<string, SavedDriveBenchmark>(StringComparer.OrdinalIgnoreCase);
        }

        string json = File.ReadAllText(BenchmarksFilePath);
        var parsed = JsonSerializer.Deserialize<Dictionary<string, SavedDriveBenchmark>>(json);
        return parsed != null
            ? new Dictionary<string, SavedDriveBenchmark>(parsed, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SavedDriveBenchmark>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies that a candidate file can be read right now and determines whether it supports
    /// unbuffered (<c>FILE_FLAG_NO_BUFFERING</c>) access so locked or compressed files do not poison the pool.
    /// </summary>
    private static unsafe bool TryProbeSampleFile(string filePath, byte* probeBuffer, out bool supportsUnbuffered)
    {
        supportsUnbuffered = false;

        using SafeFileHandle unbufferedHandle = CreateFileW(
            filePath,
            GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagNoBuffering | FileFlagSequentialScan,
            IntPtr.Zero);

        if (!unbufferedHandle.IsInvalid)
        {
            NativeOverlappedOffset overlapped = default;
            bool ok = ReadFile(unbufferedHandle, probeBuffer, BufferSizeBytes, out uint bytesRead, &overlapped);
            if (ok && bytesRead > 0)
            {
                supportsUnbuffered = true;
                return true;
            }

            if (!ok && IsTransientFileAccessError(Marshal.GetLastPInvokeError()))
            {
                return false;
            }
        }
        else if (IsTransientFileAccessError(Marshal.GetLastPInvokeError()))
        {
            return false;
        }

        // Only probe buffered reads when unbuffered access itself failed for a non-access reason.
        try
        {
            using SafeFileHandle bufferedHandle = File.OpenHandle(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.SequentialScan);

            Span<byte> span = new(probeBuffer, BufferSizeBytes);
            return RandomAccess.Read(bufferedHandle, span, 0) > 0;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe List<(string Path, long Length)> DiscoverSampleFiles(
        string driveRoot,
        IEnumerable<string>? preferredRoots,
        IReadOnlySet<string> excludedFolderNames,
        IReadOnlySet<string> excludedFileNames,
        CancellationToken cancellationToken)
    {
        List<(string Path, long Length)> largeUnbuffered = [];
        List<(string Path, long Length)> mediumUnbuffered = [];
        List<(string Path, long Length)> smallUnbuffered = [];
        List<(string Path, long Length)> tinyUnbuffered = [];
        List<(string Path, long Length)> bufferedFallback = [];
        HashSet<string> seenFiles = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenDirs = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> queue = new();

        if (preferredRoots != null)
        {
            foreach (string root in preferredRoots)
            {
                if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root) && seenDirs.Add(root))
                {
                    queue.Enqueue(root);
                }
            }
        }

        if (Directory.Exists(driveRoot) && seenDirs.Add(driveRoot))
        {
            queue.Enqueue(driveRoot);
        }

        int visitedDirs = 0;
        var sw = Stopwatch.StartNew();
        byte* probeBuffer = (byte*)NativeMemory.AlignedAlloc(BufferSizeBytes, AlignmentBytes);

        try
        {
            // Bounded BFS keeps discovery fast even on drives with millions of files.
            while (queue.Count > 0 &&
                   visitedDirs < MaxVisitedDirectories &&
                   sw.ElapsedMilliseconds < MaxScanDurationMs &&
                   largeUnbuffered.Count < MaxSampleFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string currentDir = queue.Dequeue();
                visitedDirs++;

                try
                {
                    foreach (string file in Directory.EnumerateFiles(currentDir))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string fileName = Path.GetFileName(file);
                        if (excludedFileNames.Contains(fileName) ||
                            fileName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) ||
                            !seenFiles.Add(file))
                        {
                            continue;
                        }

                        FileInfo info;
                        try
                        {
                            info = new FileInfo(file);
                            if ((info.Attributes & ExcludedSampleAttributes) != 0 || info.Length <= 0)
                            {
                                continue;
                            }
                        }
                        catch
                        {
                            continue;
                        }

                        if (!TryProbeSampleFile(file, probeBuffer, out bool supportsUnbuffered))
                        {
                            continue;
                        }

                        if (!supportsUnbuffered)
                        {
                            if (bufferedFallback.Count < MaxSampleFiles)
                            {
                                bufferedFallback.Add((file, info.Length));
                            }
                            continue;
                        }

                        if (info.Length >= LargeMinFileSizeBytes && largeUnbuffered.Count < MaxSampleFiles)
                        {
                            largeUnbuffered.Add((file, info.Length));
                        }
                        else if (info.Length >= PreferredMinFileSizeBytes && mediumUnbuffered.Count < MaxSampleFiles)
                        {
                            mediumUnbuffered.Add((file, info.Length));
                        }
                        else if (info.Length >= SecondaryMinFileSizeBytes && smallUnbuffered.Count < MaxSampleFiles)
                        {
                            smallUnbuffered.Add((file, info.Length));
                        }
                        else if (tinyUnbuffered.Count < MaxSampleFiles)
                        {
                            tinyUnbuffered.Add((file, info.Length));
                        }

                        if (largeUnbuffered.Count >= MaxSampleFiles)
                        {
                            break;
                        }
                    }
                }
                catch
                {
                    // Skip unreadable directories without aborting discovery.
                }

                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(currentDir))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string dirName = Path.GetFileName(subDir);
                        if (excludedFolderNames.Contains(dirName) || !seenDirs.Add(subDir))
                        {
                            continue;
                        }

                        try
                        {
                            if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                            {
                                continue;
                            }
                        }
                        catch
                        {
                            continue;
                        }

                        queue.Enqueue(subDir);
                    }
                }
                catch
                {
                    // Skip inaccessible directories without aborting discovery.
                }
            }
        }
        finally
        {
            NativeMemory.AlignedFree(probeBuffer);
        }

        // Assemble up to MaxSampleFiles verified unbuffered candidates in descending size-tier priority.
        List<(string Path, long Length)> combined = [];
        void AppendUpToCap(List<(string Path, long Length)> bucket)
        {
            foreach (var item in bucket)
            {
                if (combined.Count >= MaxSampleFiles)
                {
                    return;
                }
                combined.Add(item);
            }
        }

        AppendUpToCap(largeUnbuffered);
        AppendUpToCap(mediumUnbuffered);
        AppendUpToCap(smallUnbuffered);
        AppendUpToCap(tinyUnbuffered);

        // Only fall back to buffered candidates if the volume exposed zero unbuffered-readable files.
        return combined.Count > 0 ? combined : bufferedFallback;
    }

    private static List<FileSlice> BuildWorkSlices(List<(string Path, long Length)> files, int targetSliceCount)
    {
        int minDesiredSlices = Math.Max(32, targetSliceCount * 2);
        int slicesPerFileCap = Math.Max(MaxSlicesPerFile, (int)Math.Ceiling((double)minDesiredSlices / Math.Max(1, files.Count)));

        // 1. Split each sampled file into uniform 4096-aligned 8 MB chunks so every slice represents comparable work.
        List<List<FileSlice>> perFileSlices = new(files.Count);
        int maxChunks = 0;
        foreach (var (path, length) in files)
        {
            List<FileSlice> chunks = [];
            for (long start = 0; start < length && chunks.Count < slicesPerFileCap; start += SliceChunkBytes)
            {
                long end = Math.Min(length, start + SliceChunkBytes);
                chunks.Add(new FileSlice(path, length, start, end));
            }

            if (chunks.Count > 0)
            {
                perFileSlices.Add(chunks);
                if (chunks.Count > maxChunks)
                {
                    maxChunks = chunks.Count;
                }
            }
        }

        // 2. Interleave chunks round-robin across distinct files so adjacent ring entries spread I/O across files.
        List<FileSlice> interleaved = [];
        for (int chunkIndex = 0; chunkIndex < maxChunks; chunkIndex++)
        {
            foreach (List<FileSlice> chunks in perFileSlices)
            {
                if (chunkIndex < chunks.Count)
                {
                    interleaved.Add(chunks[chunkIndex]);
                }
            }
        }

        return interleaved;
    }

    private static async Task<(BenchmarkStepResult Result, bool UsedCacheBypass, int SlicesConsumed)> RunSingleStepAsync(
        List<FileSlice> slices,
        int threads,
        int startSliceOffset,
        CancellationToken cancellationToken)
    {
        long totalBytes = 0;
        int unbufferedFailures = 0;
        int sharedSliceCursor = 0;
        var stopwatch = Stopwatch.StartNew();

        Task[] workers = new Task[threads];
        for (int workerIndex = 0; workerIndex < threads; workerIndex++)
        {
            workers[workerIndex] = Task.Run(() =>
            {
                if (!RunWorkerLoop(slices, startSliceOffset, ref sharedSliceCursor, stopwatch, ref totalBytes, cancellationToken))
                {
                    Interlocked.Increment(ref unbufferedFailures);
                }
            }, cancellationToken);
        }

        await Task.WhenAll(workers);
        stopwatch.Stop();

        double elapsedSeconds = Math.Max(0.001, stopwatch.Elapsed.TotalSeconds);
        double bytesPerSecond = totalBytes / elapsedSeconds;
        var result = new BenchmarkStepResult(threads, bytesPerSecond, totalBytes, stopwatch.Elapsed);
        return (result, unbufferedFailures == 0, Volatile.Read(ref sharedSliceCursor));
    }

    private static unsafe bool RunWorkerLoop(
        List<FileSlice> slices,
        int startSliceOffset,
        ref int sharedSliceCursor,
        Stopwatch stopwatch,
        ref long totalBytes,
        CancellationToken cancellationToken)
    {
        bool allUnbuffered = true;

        // Allocate a 4096-byte-aligned 64 KB buffer required by FILE_FLAG_NO_BUFFERING.
        byte* rawBuffer = (byte*)NativeMemory.AlignedAlloc(BufferSizeBytes, AlignmentBytes);
        try
        {
            Span<byte> alignedSpan = new(rawBuffer, BufferSizeBytes);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            while (!cancellationToken.IsCancellationRequested &&
                   stopwatch.ElapsedMilliseconds < MaxStepDurationMs &&
                   (stopwatch.ElapsedMilliseconds < MinStepDurationMs || Interlocked.Read(ref totalBytes) < MinBytesForShortStep))
            {
                // Claim the next uniform slice atomically so no thread count gets trapped in a fixed-stride subset.
                int sliceIndex = (startSliceOffset + Interlocked.Increment(ref sharedSliceCursor) - 1) % slices.Count;
                FileSlice slice = slices[sliceIndex];

                if (!ReadAndHashSlice(slice, rawBuffer, alignedSpan, hasher, stopwatch, ref totalBytes, cancellationToken))
                {
                    allUnbuffered = false;
                }
            }
        }
        finally
        {
            NativeMemory.AlignedFree(rawBuffer);
        }

        return allUnbuffered;
    }

    private static unsafe bool ReadAndHashSlice(
        FileSlice slice,
        byte* rawBuffer,
        Span<byte> alignedSpan,
        IncrementalHash hasher,
        Stopwatch stopwatch,
        ref long totalBytes,
        CancellationToken cancellationToken)
    {
        using SafeFileHandle handle = CreateFileW(
            slice.FilePath,
            GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagNoBuffering | FileFlagSequentialScan,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            if (IsTransientFileAccessError(Marshal.GetLastPInvokeError()))
            {
                // Skip transiently locked/deleted files without misreporting FILE_FLAG_NO_BUFFERING as unsupported.
                return true;
            }

            return ReadAndHashSliceBufferedFallback(slice, slice.StartOffset, alignedSpan, hasher, stopwatch, ref totalBytes, cancellationToken);
        }

        long pos = slice.StartOffset;
        while (pos < slice.EndOffset &&
               !cancellationToken.IsCancellationRequested &&
               stopwatch.ElapsedMilliseconds < MaxStepDurationMs &&
               (stopwatch.ElapsedMilliseconds < MinStepDurationMs || Interlocked.Read(ref totalBytes) < MinBytesForShortStep))
        {
            NativeOverlappedOffset overlapped = new()
            {
                Offset = (uint)(pos & 0xFFFFFFFF),
                OffsetHigh = (uint)(pos >> 32)
            };

            // Read directly via Win32 ReadFile with an explicit 4096-aligned offset and 64 KB buffer.
            bool ok = ReadFile(handle, rawBuffer, BufferSizeBytes, out uint bytesRead, &overlapped);
            if (!ok)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err == ErrorHandleEof || IsTransientFileAccessError(err))
                {
                    break;
                }

                return ReadAndHashSliceBufferedFallback(slice, pos, alignedSpan, hasher, stopwatch, ref totalBytes, cancellationToken);
            }

            if (bytesRead == 0)
            {
                break;
            }

            int bytesToCount = (int)Math.Min(bytesRead, slice.EndOffset - pos);
            hasher.AppendData(alignedSpan[..bytesToCount]);
            Interlocked.Add(ref totalBytes, bytesToCount);
            pos += bytesRead;
        }

        return true;
    }

    private static bool ReadAndHashSliceBufferedFallback(
        FileSlice slice,
        long startOffset,
        Span<byte> buffer,
        IncrementalHash hasher,
        Stopwatch stopwatch,
        ref long totalBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            using SafeFileHandle fallbackHandle = File.OpenHandle(
                slice.FilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.SequentialScan);

            long pos = startOffset;
            while (pos < slice.EndOffset &&
                   !cancellationToken.IsCancellationRequested &&
                   stopwatch.ElapsedMilliseconds < MaxStepDurationMs &&
                   (stopwatch.ElapsedMilliseconds < MinStepDurationMs || Interlocked.Read(ref totalBytes) < MinBytesForShortStep))
            {
                int bytesRead = RandomAccess.Read(fallbackHandle, buffer, pos);
                if (bytesRead <= 0)
                {
                    break;
                }

                int bytesToCount = (int)Math.Min(bytesRead, slice.EndOffset - pos);
                hasher.AppendData(buffer[..bytesToCount]);
                Interlocked.Add(ref totalBytes, bytesToCount);
                pos += bytesRead;
            }
        }
        catch
        {
            // Ignore transient read errors on individual sample files.
        }

        return false;
    }
}
