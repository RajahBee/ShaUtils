using System.Diagnostics;
using System.IO;

namespace ShaUtils;

public static class Crc64
{
    private const ulong Polynomial = 0x923282036A7F594B; // Reflected polynomial for ECMA-182
    private static readonly ulong[] Table = new ulong[256];

    static Crc64()
    {
        for (uint i = 0; i < 256; i++)
        {
            ulong crc = i;
            for (int j = 0; j < 8; j++)
            {
                if ((crc & 1) != 0)
                {
                    crc = (crc >> 1) ^ Polynomial;
                }
                else
                {
                    crc >>= 1;
                }
            }
            Table[i] = crc;
        }
    }

    public static ulong Calculate(byte[] buffer, int offset, int count, ulong seed = 0)
    {
        ulong crc = ~seed;
        for (int i = 0; i < count; i++)
        {
            byte index = (byte)((crc ^ buffer[offset + i]) & 0xFF);
            crc = (crc >> 8) ^ Table[index];
        }
        return ~crc;
    }

    /// <summary>
    /// Asynchronously computes the ECMA-182 CRC-64 checksum of a file, optionally reporting
    /// per-slot progress updates and incremental byte deltas roughly every 250 ms.
    /// </summary>
    /// <param name="filePath">Full path to the file to checksum.</param>
    /// <param name="token">Cancellation token used to abort reading.</param>
    /// <param name="progress">Optional progress sink for per-worker slot updates.</param>
    /// <param name="slotIndex">Worker slot index associated with <paramref name="progress"/>; negative to skip slot updates.</param>
    /// <param name="onBytesRead">Optional callback receiving incremental bytes read since the previous invocation.</param>
    /// <returns>The computed 64-bit CRC value.</returns>
    public static async Task<ulong> CalculateAsync(
        string filePath,
        CancellationToken token,
        IProgress<ProgressReport>? progress = null,
        int slotIndex = -1,
        Action<long>? onBytesRead = null)
    {
        const int bufferSize = 1024 * 64; // 64KB buffer
        var buffer = new byte[bufferSize];
        ulong crc = 0;
        long totalBytesRead = 0;
        long reportedBytes = 0;
        var stopwatch = new Stopwatch();
        var lastReportTime = DateTime.MinValue;

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        long fileLength = stream.Length;

        int bytesRead;
        stopwatch.Start();
        try
        {
            while ((bytesRead = await stream.ReadAsync(buffer, token)) > 0)
            {
                crc = Calculate(buffer, 0, bytesRead, crc);
                totalBytesRead += bytesRead;

                if (DateTime.UtcNow - lastReportTime > TimeSpan.FromMilliseconds(250))
                {
                    long delta = totalBytesRead - reportedBytes;
                    if (delta > 0)
                    {
                        reportedBytes = totalBytesRead;
                        onBytesRead?.Invoke(delta);
                    }

                    if (progress != null && slotIndex >= 0)
                    {
                        var elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
                        if (elapsedSeconds > 0)
                        {
                            var speed = (long)(totalBytesRead / elapsedSeconds);
                            var remainingBytes = fileLength - totalBytesRead;
                            var estimatedSecondsRemaining = speed > 0 ? (double)remainingBytes / speed : 0;
                            var percentage = (int)((double)totalBytesRead / fileLength * 100);

                            string statusText = $"{MainWindow.FormatFileSize(speed)}/s";
                            if (estimatedSecondsRemaining > 3)
                            {
                                statusText += $" {MainWindow.FormatTimeSpan(TimeSpan.FromSeconds(estimatedSecondsRemaining))}";
                            }

                            progress.Report(new ProgressReport
                            {
                                Type = ProgressReport.ReportType.SlotUpdate,
                                UpdateType = ProgressReport.SlotUpdateType.InProgress,
                                SlotIndex = slotIndex,
                                ProgressPercentage = percentage,
                                StatusText = statusText
                            });
                        }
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

        return crc;
    }
}
