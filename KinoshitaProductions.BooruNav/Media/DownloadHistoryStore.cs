using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace KinoshitaProductions.BooruNav.Media;

public enum DownloadHistoryOutcome { Succeeded, Failed, Canceled, Skipped }

public sealed record DownloadHistoryEntry(DateTimeOffset CompletedAt, string Source, string? FileName,
    bool IsBulk, DownloadHistoryOutcome Outcome, int Saved, int Skipped, int Failed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? RecentFiles { get; init; }
}

/// <summary>Stores a bounded transfer history without source URLs or authentication data.</summary>
public sealed class DownloadHistoryStore(string path)
{
    public const int MaximumEntries = 100;
    public const int MaximumRecentFiles = 20;
    public string? LastRecoveryBackupPath { get; private set; }
    public event EventHandler? Changed;

    public async Task<IReadOnlyList<DownloadHistoryEntry>> ReadAsync()
    {
        using var lease = await LockAsync().ConfigureAwait(false);
        return (await ReadDocumentAsync(recover: false).ConfigureAwait(false)).Entries;
    }

    public async Task AppendAsync(DownloadHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Source is null || !Enum.IsDefined(entry.Outcome) || entry.Saved < 0 || entry.Skipped < 0 || entry.Failed < 0)
            throw new ArgumentException("Invalid download history entry.", nameof(entry));
        var normalized = entry with
        {
            Source = Limit(entry.Source, 128),
            FileName = entry.FileName is null ? null : FileName(entry.FileName),
            RecentFiles = entry.RecentFiles?.OfType<string>().Select(FileName)
                .Where(file => !string.IsNullOrWhiteSpace(file)).Take(MaximumRecentFiles).ToArray()
        };
        using (var lease = await LockAsync().ConfigureAwait(false))
        {
            var read = await ReadDocumentAsync(recover: true).ConfigureAwait(false);
            if (read.RequiresRecovery)
            {
                var backup = path + ".recovered-" + Guid.NewGuid().ToString("N") + ".json";
                File.Copy(path, backup, overwrite: false);
                LastRecoveryBackupPath = backup;
                Trace.TraceWarning("Download history recovered. The original document was preserved in a recovery backup.");
            }
            await WriteAsync(read.Entries.Prepend(normalized).Take(MaximumEntries).ToArray()).ConfigureAwait(false);
        }
        NotifyChanged();
    }

    public async Task ClearAsync()
    {
        using (var lease = await LockAsync().ConfigureAwait(false))
            await WriteAsync([]).ConfigureAwait(false);
        NotifyChanged();
    }

    private async Task<HistoryRead> ReadDocumentAsync(bool recover)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous); }
        catch (FileNotFoundException) { return new([], false); }
        await using (stream)
        {
            try
            {
                // 100 entries with 20 filenames may exceed 3 MiB after JSON Unicode escaping.
                if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("Download history is too large.");
                using var document = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("Version", out var version) ||
                    version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
                    !document.RootElement.TryGetProperty("Entries", out var items) || items.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Unsupported download history.");

                var entries = new List<DownloadHistoryEntry>();
                var invalid = items.GetArrayLength() > MaximumEntries;
                foreach (var item in items.EnumerateArray())
                {
                    DownloadHistoryEntry? entry;
                    try { entry = item.Deserialize(DownloadHistoryJsonContext.Default.DownloadHistoryEntry); }
                    catch (JsonException) when (recover) { invalid = true; continue; }
                    if (!IsValid(entry))
                    {
                        invalid = true;
                        continue;
                    }
                    if (entries.Count < MaximumEntries) entries.Add(entry!);
                }
                if (invalid && !recover) throw new InvalidDataException("Invalid download history entries.");
                return new(entries.ToArray(), invalid);
            }
            catch (Exception error) when (recover && error is JsonException or InvalidDataException)
            {
                return new([], true);
            }
        }
    }

    private static bool IsValid(DownloadHistoryEntry? entry) => entry is not null &&
        entry.Source is { Length: <= 128 } && entry.FileName?.Length is not > 260 && Enum.IsDefined(entry.Outcome) &&
        entry.Saved >= 0 && entry.Skipped >= 0 && entry.Failed >= 0 &&
        (entry.RecentFiles is null || entry.RecentFiles.Length <= MaximumRecentFiles &&
            entry.RecentFiles.All(file => file is { Length: > 0 and <= 260 } && file == FileName(file)));

    private async Task WriteAsync(DownloadHistoryEntry[] entries)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, new DownloadHistoryDocument(1, entries),
                    DownloadHistoryJsonContext.Default.DownloadHistoryDocument).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<FileStream> LockAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(5)) throw;
                await Task.Delay(40).ConfigureAwait(false);
            }
        }
    }

    private static string Limit(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];
    private static string FileName(string value) => Limit(value.Replace('\\', '/').Split('/')[^1], 260);
    private void NotifyChanged()
    {
        if (Changed is not { } changed) return;
        foreach (EventHandler observer in changed.GetInvocationList())
        {
            try { observer(this, EventArgs.Empty); }
            catch (Exception error) { Trace.TraceWarning("Unable to refresh download history: {0}", error.GetType().Name); }
        }
    }
    private sealed record HistoryRead(DownloadHistoryEntry[] Entries, bool RequiresRecovery);
}

internal sealed record DownloadHistoryDocument(int Version, DownloadHistoryEntry[] Entries);

[JsonSerializable(typeof(DownloadHistoryDocument))]
[JsonSerializable(typeof(DownloadHistoryEntry))]
internal partial class DownloadHistoryJsonContext : JsonSerializerContext { }
