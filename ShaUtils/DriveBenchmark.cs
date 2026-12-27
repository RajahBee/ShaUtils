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

    private const int AlignmentBytes = 4096;
    private const int BufferSizeBytes = 64 * 1024;
    private const int MaxSampleFiles = 32;
    private const long PreferredMinFileSizeBytes = 1024 * 1024; // 1 MB
    private const long SecondaryMinFileSizeBytes = 64 * 1024;   // 64 KB
    private const long MaxPoolBytes = 512L * 1024 * 1024;       // 512 MB
    private const int MaxVisitedDirectories = 1500;
    private const int MaxScanDurationMs = 2500;
    private const int MinStepDurationMs = 1250;
    private const int MaxStepDurationMs = 3000;
    private const long MinBytesForShortStep = 4 * 1024 * 1024;  // 4 MB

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
    /// Generates the hybrid thread-count test sequence up to <paramref name="maxThreads"/>:
    /// linear (<c>1, 2, 3, 4</c>), then +2 (<c>6, 8, 10, 12</c>), then +4 (<c>16, 20, ...</c>).
    /// </summary>
    /// <param name="maxThreads">Maximum allowed thread count (must be at least 1).</param>
    /// <returns>An ascending list of distinct thread counts ending at or below <paramref name="maxThreads"/>.</returns>
    public static IReadOnlyList<int> BuildThreadSequence(int maxThreads)
    {
        int clampedMax = Math.Max(1, maxThreads);
        List<int> sequence = [];

        for (int t = 1; t <= 4 && t <= clampedMax; t++)
        {
            sequence.Add(t);
        }

        for (int t = 6; t <= 12 && t <= clampedMax; t += 2)
        {
            sequence.Add(t);
        }

        for (int t = 16; t < clampedMax; t += 4)
        {
            sequence.Add(t);
        }

        if (sequence[^1] != clampedMax)
        {
            sequence.Add(clampedMax);
        }

        return sequence;
    }

    /// <summary>
    /// Evaluates whether the benchmark should terminate early due to slowdown/thrashing or diminishing returns.
    /// </summary>
    /// <param name="steps">Completed benchmark steps in order of execution.</param>
    /// <param name="reason">When returning <see langword="true"/>, describes why probing stopped.</param>
    /// <returns><see langword="true"/> if further thread counts should be skipped; otherwise, <see langword="false"/>.</returns>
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

        // 1. Stop immediately when throughput drops significantly below the best measured speed (typical HDD thrashing).
        if (bestSpeed > 0 && current.BytesPerSecond < bestSpeed * 0.92)
        {
            reason = "slowdown detected (>8% below peak)";
            return true;
        }

        // 2. Stop if speed declined two steps in a row even if each drop was modest.
        if (steps.Count >= 3 &&
            current.BytesPerSecond < previous.BytesPerSecond &&
            previous.BytesPerSecond < steps[^3].BytesPerSecond)
        {
            reason = "two consecutive speed decreases";
            return true;
        }

        // 3. Stop on plateau / diminishing returns so fast drives don't burn extra CPU threads for negligible gain.
        double gainFromPrev = previous.BytesPerSecond > 0
            ? (current.BytesPerSecond - previous.BytesPerSecond) / previous.BytesPerSecond
            : 0;

        if (current.Threads > 2 && gainFromPrev < 0.03)
        {
            reason = "throughput plateaued (<3% gain)";
            return true;
        }

        if (steps.Count >= 3)
        {
            double prevGain = steps[^3].BytesPerSecond > 0
                ? (previous.BytesPerSecond - steps[^3].BytesPerSecond) / steps[^3].BytesPerSecond
                : 0;

            if (gainFromPrev < 0.05 && prevGain < 0.05)
            {
                reason = "diminishing returns (<5% gain for two steps)";
                return true;
            }
        }

        return false;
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
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driveRoot);
        ArgumentNullException.ThrowIfNull(excludedFolderNames);
        ArgumentNullException.ThrowIfNull(excludedFileNames);

        int clampedMax = Math.Max(1, maxThreads);

        // 1. Discover a read-only sample pool of existing files without creating any temp files on disk.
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

        // 2. Run increasing thread counts with rotated starting slices so later passes hit fresh disk regions.
        List<BenchmarkStepResult> steps = [];
        double peakSpeed = 0;
        bool usedCacheBypassAll = true;
        bool warnedFallback = false;
        string stopReason = "tested up to maximum thread count";
        int sliceOffset = 0;

        for (int i = 0; i < sequence.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int threads = sequence[i];

            (BenchmarkStepResult stepResult, bool stepUsedCacheBypass) = await RunSingleStepAsync(
                slices,
                threads,
                sliceOffset,
                cancellationToken);

            sliceOffset = (sliceOffset + threads) % slices.Count;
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

            string threadLabel = threads == 1 ? "1 thread" : $"{threads} threads";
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

            if (ShouldStopEarly(steps, out string earlyReason))
            {
                stopReason = earlyReason;
                progress?.Report($"Benchmark [{threadLabel}]: {mbPerSec:F1} MB/s{deltaNote} — {earlyReason}, stopping.");
                break;
            }

            progress?.Report($"Benchmark [{threadLabel}]: {mbPerSec:F1} MB/s{deltaNote}");
        }

        // 3. Pick the lowest thread count that stays within 95% of peak measured throughput.
        int recommendedThreads = SelectOptimalThreadCount(steps);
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

    private static List<(string Path, long Length)> DiscoverSampleFiles(
        string driveRoot,
        IEnumerable<string>? preferredRoots,
        IReadOnlySet<string> excludedFolderNames,
        IReadOnlySet<string> excludedFileNames,
        CancellationToken cancellationToken)
    {
        List<(string Path, long Length)> preferredSamples = [];
        List<(string Path, long Length)> secondarySamples = [];
        List<(string Path, long Length)> tinySamples = [];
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

        long poolBytes = 0;
        int visitedDirs = 0;
        var sw = Stopwatch.StartNew();

        // Bounded BFS keeps discovery fast even on drives with millions of files.
        while (queue.Count > 0 &&
               visitedDirs < MaxVisitedDirectories &&
               sw.ElapsedMilliseconds < MaxScanDurationMs &&
               (preferredSamples.Count < MaxSampleFiles || poolBytes < MaxPoolBytes))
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
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0)
                        {
                            continue;
                        }
                    }
                    catch
                    {
                        continue;
                    }

                    if (info.Length >= PreferredMinFileSizeBytes && preferredSamples.Count < MaxSampleFiles)
                    {
                        preferredSamples.Add((file, info.Length));
                        poolBytes += Math.Min(info.Length, 64L * 1024 * 1024);
                    }
                    else if (info.Length >= SecondaryMinFileSizeBytes && secondarySamples.Count < MaxSampleFiles)
                    {
                        secondarySamples.Add((file, info.Length));
                    }
                    else if (tinySamples.Count < MaxSampleFiles)
                    {
                        tinySamples.Add((file, info.Length));
                    }

                    if (preferredSamples.Count >= MaxSampleFiles && poolBytes >= MaxPoolBytes)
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

        if (preferredSamples.Count >= 4)
        {
            return preferredSamples;
        }

        // Top up with smaller files when a drive has few files >= 1 MB.
        List<(string Path, long Length)> combined = [.. preferredSamples];
        foreach (var item in secondarySamples)
        {
            if (combined.Count >= MaxSampleFiles)
            {
                break;
            }
            combined.Add(item);
        }

        if (combined.Count == 0)
        {
            combined.AddRange(tinySamples);
        }

        return combined;
    }

    private static List<FileSlice> BuildWorkSlices(List<(string Path, long Length)> files, int targetSliceCount)
    {
        List<FileSlice> slices = [];
        foreach (var (path, length) in files)
        {
            slices.Add(new FileSlice(path, length, 0, length));
        }

        // If fewer distinct files exist than worker threads, split the largest files into 4096-aligned offsets
        // so concurrent threads read separate regions rather than fighting over offset 0.
        if (slices.Count < targetSliceCount)
        {
            var largestFiles = files
                .Where(f => f.Length >= BufferSizeBytes * 4L)
                .OrderByDescending(f => f.Length)
                .ToList();

            if (largestFiles.Count > 0)
            {
                List<FileSlice> splitSlices = [];
                int chunksPerFile = Math.Max(2, (int)Math.Ceiling((double)targetSliceCount / largestFiles.Count));
                foreach (var (path, length) in largestFiles)
                {
                    long rawChunk = length / chunksPerFile;
                    long alignedChunk = Math.Max(BufferSizeBytes, rawChunk / AlignmentBytes * AlignmentBytes);
                    for (long start = 0; start < length && splitSlices.Count < targetSliceCount * 2; start += alignedChunk)
                    {
                        long end = Math.Min(length, start + alignedChunk);
                        splitSlices.Add(new FileSlice(path, length, start, end));
                    }
                }

                if (splitSlices.Count > slices.Count)
                {
                    return splitSlices;
                }
            }
        }

        return slices;
    }

    private static async Task<(BenchmarkStepResult Result, bool UsedCacheBypass)> RunSingleStepAsync(
        List<FileSlice> slices,
        int threads,
        int startSliceOffset,
        CancellationToken cancellationToken)
    {
        long totalBytes = 0;
        int unbufferedFailures = 0;
        var stopwatch = Stopwatch.StartNew();

        Task[] workers = new Task[threads];
        for (int workerIndex = 0; workerIndex < threads; workerIndex++)
        {
            int initialIndex = (startSliceOffset + workerIndex) % slices.Count;
            workers[workerIndex] = Task.Run(() =>
            {
                if (!RunWorkerLoop(slices, threads, initialIndex, stopwatch, ref totalBytes, cancellationToken))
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
        return (result, unbufferedFailures == 0);
    }

    private static unsafe bool RunWorkerLoop(
        List<FileSlice> slices,
        int threads,
        int initialIndex,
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

            int sliceCursor = initialIndex;
            while (!cancellationToken.IsCancellationRequested &&
                   stopwatch.ElapsedMilliseconds < MaxStepDurationMs &&
                   (stopwatch.ElapsedMilliseconds < MinStepDurationMs || Interlocked.Read(ref totalBytes) < MinBytesForShortStep))
            {
                FileSlice slice = slices[sliceCursor];
                sliceCursor = (sliceCursor + threads) % slices.Count;
                if (slices.Count > 1 && sliceCursor == initialIndex)
                {
                    sliceCursor = (sliceCursor + 1) % slices.Count;
                }

                if (!ReadAndHashSlice(slice, alignedSpan, hasher, stopwatch, ref totalBytes, cancellationToken))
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

    private static bool ReadAndHashSlice(
        FileSlice slice,
        Span<byte> alignedSpan,
        IncrementalHash hasher,
        Stopwatch stopwatch,
        ref long totalBytes,
        CancellationToken cancellationToken)
    {
        bool usedUnbuffered = true;
        SafeFileHandle? handle = CreateFileW(
            slice.FilePath,
            GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagNoBuffering | FileFlagSequentialScan,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            usedUnbuffered = false;
            try
            {
                handle = File.OpenHandle(
                    slice.FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    FileOptions.SequentialScan);
            }
            catch
            {
                return false;
            }
        }

        using (handle)
        {
            long pos = slice.StartOffset;
            while (pos < slice.EndOffset &&
                   !cancellationToken.IsCancellationRequested &&
                   stopwatch.ElapsedMilliseconds < MaxStepDurationMs &&
                   (stopwatch.ElapsedMilliseconds < MinStepDurationMs || Interlocked.Read(ref totalBytes) < MinBytesForShortStep))
            {
                int bytesRead;
                try
                {
                    // Always pass the full 64 KB aligned buffer so unbuffered reads satisfy sector-multiple requirements.
                    bytesRead = RandomAccess.Read(handle, alignedSpan, pos);
                }
                catch (IOException)
                {
                    // Retry once with standard buffered sequential access if an exotic filesystem rejects unbuffered reads.
                    if (!usedUnbuffered)
                    {
                        break;
                    }

                    return ReadAndHashSliceBufferedFallback(slice, pos, alignedSpan, hasher, stopwatch, ref totalBytes, cancellationToken);
                }
                catch
                {
                    break;
                }

                if (bytesRead <= 0)
                {
                    break;
                }

                int bytesToCount = (int)Math.Min(bytesRead, slice.EndOffset - pos);
                hasher.AppendData(alignedSpan[..bytesToCount]);
                Interlocked.Add(ref totalBytes, bytesToCount);
                pos += bytesRead;
            }
        }

        return usedUnbuffered;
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
