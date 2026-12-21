using System.Text.Json;
using KinoshitaProductions.BooruNav.Media;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class DownloadHistoryRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("booruluma-history-recovery-");
    private string HistoryPath => Path.Combine(_directory.FullName, "history.json");
    private static DownloadHistoryEntry Entry(string name) =>
        new(DateTimeOffset.UtcNow, "Safebooru", name, false, DownloadHistoryOutcome.Succeeded, 1, 0, 0);

    [Theory]
    [InlineData("{\"Version\":1,\"Entries\":[")]
    [InlineData("{\"Version\":2,\"Entries\":[]}")]
    [InlineData("null")]
    public async Task Append_recovers_an_unreadable_document_and_preserves_its_exact_bytes(string contents)
    {
        await File.WriteAllTextAsync(HistoryPath, contents, TestContext.Current.CancellationToken);
        var history = new DownloadHistoryStore(HistoryPath);
        await history.AppendAsync(Entry("new.jpg"));

        var backup = history.LastRecoveryBackupPath.ShouldNotBeNull();
        (await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken)).ShouldBe(contents);
        (await new DownloadHistoryStore(HistoryPath).ReadAsync()).Single().FileName.ShouldBe("new.jpg");
        await history.AppendAsync(Entry("second.jpg"));
        (await history.ReadAsync()).Count.ShouldBe(2);
        Directory.GetFiles(_directory.FullName, "*.recovered-*").Length.ShouldBe(1);
    }

    [Fact]
    public async Task Recovery_preserves_valid_entries_when_another_entry_is_invalid()
    {
        var valid = JsonSerializer.Serialize(Entry("kept.jpg"));
        var contents = "{\"Version\":1,\"Entries\":[" + valid + ",null,{\"Saved\":\"broken\"}]}";
        await File.WriteAllTextAsync(HistoryPath, contents, TestContext.Current.CancellationToken);
        var history = new DownloadHistoryStore(HistoryPath);

        await Should.ThrowAsync<JsonException>(() => history.ReadAsync());
        await history.AppendAsync(Entry("new.jpg"));
        (await history.ReadAsync()).Select(entry => entry.FileName).ShouldBe(["new.jpg", "kept.jpg"]);
        (await File.ReadAllTextAsync(history.LastRecoveryBackupPath!, TestContext.Current.CancellationToken)).ShouldBe(contents);
    }

    [Fact]
    public async Task Multiple_store_instances_serialize_appends_without_losing_completed_downloads()
    {
        await Task.WhenAll(Enumerable.Range(0, 30).Select(index =>
            new DownloadHistoryStore(HistoryPath).AppendAsync(Entry($"{index}.jpg"))));

        var entries = await new DownloadHistoryStore(HistoryPath).ReadAsync();
        entries.Count.ShouldBe(30);
        entries.Select(entry => entry.FileName).Distinct().Count().ShouldBe(30);
    }

    [Fact]
    public async Task Notifications_run_after_commit_and_allow_reentrant_reads_even_if_another_observer_throws()
    {
        var history = new DownloadHistoryStore(HistoryPath);
        var observedCounts = new List<int>();
        history.Changed += (_, _) => throw new InvalidOperationException("Fixture observer failure");
        history.Changed += (_, _) => observedCounts.Add(history.ReadAsync().GetAwaiter().GetResult().Count);
        await history.AppendAsync(Entry("file.jpg"));
        await history.ClearAsync();
        observedCounts.ShouldBe([1, 0]);
    }

    [Fact]
    public async Task Recent_files_are_bounded_and_remove_both_platforms_path_separators()
    {
        var history = new DownloadHistoryStore(HistoryPath);
        await history.AppendAsync(Entry(@"C:\private\main.jpg") with
        {
            Outcome = DownloadHistoryOutcome.Skipped,
            RecentFiles = ["/private/", @"C:\private\one.jpg", "/private/two.jpg", .. Enumerable.Range(0, 25).Select(i => $"/private/{i}.png")]
        });
        var entry = (await history.ReadAsync()).Single();
        entry.FileName.ShouldBe("main.jpg");
        entry.Outcome.ShouldBe(DownloadHistoryOutcome.Skipped);
        entry.RecentFiles!.Length.ShouldBe(DownloadHistoryStore.MaximumRecentFiles);
        entry.RecentFiles.Take(2).ShouldBe(["one.jpg", "two.jpg"]);
        (await File.ReadAllTextAsync(HistoryPath, TestContext.Current.CancellationToken)).ShouldNotContain("private");
    }

    [Fact]
    public async Task Fully_populated_history_with_escaped_unicode_names_remains_readable()
    {
        var name = new string('\u4e00', 260);
        var entry = Entry(name) with
        {
            RecentFiles = Enumerable.Repeat(name, DownloadHistoryStore.MaximumRecentFiles).ToArray()
        };
        var contents = JsonSerializer.Serialize(new
        {
            Version = 1,
            Entries = Enumerable.Repeat(entry, DownloadHistoryStore.MaximumEntries).ToArray()
        });
        contents.Length.ShouldBeGreaterThan(3 * 1024 * 1024);
        await File.WriteAllTextAsync(HistoryPath, contents, TestContext.Current.CancellationToken);
        var history = new DownloadHistoryStore(HistoryPath);
        await history.AppendAsync(Entry("latest.jpg"));
        var entries = await history.ReadAsync();
        entries.Count.ShouldBe(DownloadHistoryStore.MaximumEntries);
        entries[0].FileName.ShouldBe("latest.jpg");
        entries[1].RecentFiles![0].ShouldBe(name);
        history.LastRecoveryBackupPath.ShouldBeNull();
    }

    [Fact]
    public async Task Invalid_append_does_not_poison_valid_history_or_notify_observers()
    {
        var history = new DownloadHistoryStore(HistoryPath);
        await history.AppendAsync(Entry("kept.jpg"));
        var notified = false;
        history.Changed += (_, _) => notified = true;
        await Should.ThrowAsync<ArgumentException>(() => history.AppendAsync(Entry("invalid.jpg") with { Saved = -1 }));
        notified.ShouldBeFalse();
        (await history.ReadAsync()).Single().FileName.ShouldBe("kept.jpg");
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
