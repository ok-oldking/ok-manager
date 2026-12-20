using System.Globalization;
using System.Text.Json;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

public enum ReportRange { All, ThreeDays, SevenDays, OneMonth }

public sealed partial class RunHistoryStoreService
{
    public async Task<(int Entries, int Folders, int Failed)> CleanAsync(ReportRange range, DateTimeOffset now)
    {
        var cutoff = range switch
        {
            ReportRange.All => DateTimeOffset.MaxValue,
            ReportRange.ThreeDays => now.AddDays(-3),
            ReportRange.SevenDays => now.AddDays(-7),
            ReportRange.OneMonth => now.AddMonths(-1),
            _ => throw new ArgumentOutOfRangeException(nameof(range))
        };

        await _ioLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var root = RunMonitor.ReportsRoot(_paths);
            if (!Directory.Exists(root)) return default;
            // Never recurse into a redirected logs/reports directory.
            foreach (var path in new[] { _paths.LogsDirectory, root, HistoryFilePath, HistoryFilePath + ".tmp" })
                if ((Directory.Exists(path) || File.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException(path);

            // Fail closed on malformed history. Only delete folders discovered under the reports root.
            var entries = File.Exists(HistoryFilePath)
                ? JsonSerializer.Deserialize<List<RunHistoryEntry>>(File.ReadAllText(HistoryFilePath), JsonOptions)
                    ?? throw new JsonException()
                : [];
            var keep = entries.Where(e => e.StartedAt >= cutoff).ToList();
            var protectedPaths = keep.SelectMany(e => e.Items).Select(i => i.ReportPath)
                .Where(p => !string.IsNullOrEmpty(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var failedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deleted = 0;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                var report = Path.Combine(dir, "report.html");
                if (name.Length <= 16 || name[^16] != '-' || protectedPaths.Contains(report)
                    || !DateTimeOffset.TryParseExact(name[^15..], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeLocal, out var start) || start >= cutoff) continue;
                try
                {
                    if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint) || !File.Exists(report)) continue;
                    Directory.Delete(dir, recursive: true);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failedPaths.Add(report);
                }
            }
            keep.AddRange(entries.Where(e => e.StartedAt < cutoff &&
                e.Items.Any(i => i.ReportPath is { } p && failedPaths.Contains(p))));
            if (keep.Count != entries.Count) WriteStoredEntries(keep);
            return (entries.Count - keep.Count, deleted, failedPaths.Count);
        }
        finally { _ioLock.Release(); }
    }
}
