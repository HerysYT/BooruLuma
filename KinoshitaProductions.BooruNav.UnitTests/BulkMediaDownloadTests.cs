using System.Net;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class BulkMediaDownloadTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Selection_deduplicates_posts_per_site_and_includes_every_media_item()
    {
        var first = Post(1, mediaCount: 2);
        var otherSite = Post(1) with { SiteId = "https://other.example/" };
        var found = await CollectAsync(BulkMediaDownload.FromPosts([first, first, otherSite], Token));
        found.Count.ShouldBe(3);
        found.Select(item => item.MediaNumber).ShouldBe(new int?[] { 1, 2, null });
        found[2].Post.SiteId.ShouldBe(otherSite.SiteId);
    }

    [Fact]
    public async Task An_album_that_does_not_open_fails_alone()
    {
        NozomiPost Album(uint id) => Post(id) with { NeedsAlbumDetails = true };
        static Task<NozomiPost> Open(NozomiPost post, CancellationToken token) => post.Id == 2
            ? Task.FromException<NozomiPost>(new InvalidDataException())
            : Task.FromResult(Post(post.Id, mediaCount: 2));

        var saved = new System.Collections.Concurrent.ConcurrentBag<uint>();
        var result = await BulkMediaDownload.RunAsync(BulkMediaDownload.FromPosts([Album(1), Album(2), Album(3)], Token, Open),
            async (item, token) =>
            {
                await Task.Delay(20, token);
                saved.Add(item.Post.Id);
                return BulkDownloadOutcome.Saved;
            }, null, Token);

        result.ShouldBe(new BulkDownloadProgress(4, 0, 1));
        saved.Order().ShouldBe(new uint[] { 1, 1, 3, 3 });
    }

    [Fact]
    public async Task Albums_that_all_need_an_account_or_hit_the_site_limit_are_reported()
    {
        foreach (var error in new Exception[] { new BooruAuthenticationException(),
            new DownloadHttpException("", HttpStatusCode.TooManyRequests) })
        {
            var thrown = await Should.ThrowAsync<Exception>(() => BulkMediaDownload.RunAsync(
                BulkMediaDownload.FromPosts([Post(1) with { NeedsAlbumDetails = true }], Token,
                    (_, _) => Task.FromException<NozomiPost>(error)),
                (_, _) => Task.FromResult(BulkDownloadOutcome.Saved), null, Token));
            thrown.ShouldBeSameAs(error);
        }
    }

    [Fact]
    public async Task Search_streams_through_empty_filtered_pages_and_overlapping_pages()
    {
        var calls = new List<int>();
        Task<NozomiPage> Fetch(int offset, CancellationToken token)
        {
            calls.Add(offset);
            return Task.FromResult(offset switch
            {
                0 => new NozomiPage([Post(1)], 30, true, null),
                30 => new NozomiPage([], 60, true, null),
                60 => new NozomiPage([Post(1), Post(2)], 90, true, null),
                90 => new NozomiPage([Post(3)], 120, false, null),
                _ => throw new InvalidOperationException()
            });
        }
        await using var iterator = BulkMediaDownload.FromSearch(Fetch, Token).GetAsyncEnumerator(Token);
        (await iterator.MoveNextAsync()).ShouldBeTrue();
        calls.ShouldBe(new[] { 0 });
        var ids = new List<uint> { iterator.Current.Post.Id };
        while (await iterator.MoveNextAsync())
            ids.Add(iterator.Current.Post.Id);
        ids.ShouldBe(new uint[] { 1, 2, 3 });
        calls.ShouldBe(new[] { 0, 30, 60, 90 });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_rejects_nonadvancing_and_repeated_pages(bool repeated)
    {
        var calls = 0;
        Task<NozomiPage> Fetch(int offset, CancellationToken token)
        {
            calls++;
            return Task.FromResult(new NozomiPage([Post(1)], repeated ? offset + 1 : offset, true, null));
        }
        await Should.ThrowAsync<InvalidDataException>(() => CollectAsync(BulkMediaDownload.FromSearch(Fetch, Token)));
        calls.ShouldBe(repeated ? 2 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queue_limits_concurrency_and_reports_each_success_skip_and_failure_once(bool invalidFile)
    {
        var entered = 0;
        var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = new List<BulkDownloadProgress>();
        async Task<BulkDownloadOutcome> Save(BulkMediaItem item, CancellationToken token)
        {
            if (Interlocked.Increment(ref entered) == 2)
                twoStarted.TrySetResult();
            await release.Task.WaitAsync(token);
            return item.Post.Id switch
            {
                1 => BulkDownloadOutcome.Saved,
                2 => BulkDownloadOutcome.Skipped,
                _ when invalidFile => throw new InvalidDataException("fixture truncated media"),
                _ => throw new IOException("fixture write failure")
            };
        }
        var run = BulkMediaDownload.RunAsync(BulkMediaDownload.FromPosts([Post(1), Post(2), Post(3)], Token),
            Save, new InlineProgress(snapshots.Add), Token);
        try
        {
            await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            entered.ShouldBe(2);
        }
        finally
        {
            release.TrySetResult();
        }
        (await run).ShouldBe(new BulkDownloadProgress(1, 1, 1));
        snapshots.Select(value => value.Saved + value.Skipped + value.Failed).ShouldBe(new[] { 0, 1, 2, 3 });
    }

    [Fact]
    public async Task Exhausted_rate_limit_stops_the_batch_and_cancels_the_other_download()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingCancelled = false;
        var calls = 0;
        var snapshots = new List<BulkDownloadProgress>();
        var time = new RetryTimeProvider();
        async Task<BulkDownloadOutcome> Save(BulkMediaItem item, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            if (item.Post.Id == 1)
            {
                await started.Task.WaitAsync(token);
                throw new HttpRequestException("fixture rate limit", null, HttpStatusCode.TooManyRequests);
            }
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                siblingCancelled = true;
                throw;
            }
            return BulkDownloadOutcome.Saved;
        }
        var error = await Should.ThrowAsync<HttpRequestException>(() => BulkMediaDownload.RunAsync(
            BulkMediaDownload.FromPosts([Post(1), Post(2), Post(3)], Token), Save,
            new InlineProgress(snapshots.Add), Token, new DownloadRetry(time)));
        error.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        calls.ShouldBe(4);
        siblingCancelled.ShouldBeTrue();
        snapshots.ShouldAllBe(value => value.Failed == 0);
        time.Delays.ShouldBe(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) });
    }

    [Fact]
    public async Task Transient_downloads_recover_and_report_only_the_final_result()
    {
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<uint, int>();
        var time = new RetryTimeProvider();
        var snapshots = new List<BulkDownloadProgress>();
        Task<BulkDownloadOutcome> Save(BulkMediaItem item, CancellationToken token)
        {
            var attempt = calls.AddOrUpdate(item.Post.Id, 1, (_, previous) => previous + 1);
            if (item.Post.Id == 1 && attempt == 1)
                throw new HttpRequestException("connection reset");
            if (item.Post.Id == 1 && attempt == 2)
                throw new IncompleteDownloadException("truncated network payload");
            if (item.Post.Id == 2 && attempt == 1)
                throw new TaskCanceledException("HTTP timeout");
            if (item.Post.Id == 2 && attempt == 2)
                throw new HttpIOException(HttpRequestError.ResponseEnded, "response ended early");
            return Task.FromResult(BulkDownloadOutcome.Saved);
        }
        var result = await BulkMediaDownload.RunAsync(BulkMediaDownload.FromPosts([Post(1), Post(2), Post(3)], Token),
            Save, new InlineProgress(snapshots.Add), Token, new DownloadRetry(time));
        result.ShouldBe(new BulkDownloadProgress(3, 0, 0));
        calls[1].ShouldBe(3);
        calls[2].ShouldBe(3);
        calls[3].ShouldBe(1);
        snapshots.Select(value => value.Saved).ShouldBe(new[] { 0, 1, 2, 3 });
    }

    [Fact]
    public async Task Permanent_storage_and_missing_file_errors_are_not_retried_and_other_files_continue()
    {
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<uint, int>();
        Task<BulkDownloadOutcome> Save(BulkMediaItem item, CancellationToken token)
        {
            calls.AddOrUpdate(item.Post.Id, 1, (_, previous) => previous + 1);
            return item.Post.Id switch
            {
                1 => throw new HttpRequestException("missing", null, HttpStatusCode.NotFound),
                2 => throw new IOException("disk full"),
                3 => throw new UnauthorizedAccessException("denied"),
                4 => throw new InvalidDataException("bad local cache"),
                _ => Task.FromResult(BulkDownloadOutcome.Saved)
            };
        }
        var time = new RetryTimeProvider();
        var result = await BulkMediaDownload.RunAsync(
            BulkMediaDownload.FromPosts([Post(1), Post(2), Post(3), Post(4), Post(5)], Token),
            Save, null, Token, new DownloadRetry(time));
        result.ShouldBe(new BulkDownloadProgress(1, 0, 4));
        calls.Values.ShouldAllBe(count => count == 1);
        time.Delays.ShouldBeEmpty();
    }

    [Fact]
    public async Task Exhausted_transient_file_failure_counts_once_and_does_not_repeat_completed_files()
    {
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<uint, int>();
        Task<BulkDownloadOutcome> Save(BulkMediaItem item, CancellationToken token)
        {
            calls.AddOrUpdate(item.Post.Id, 1, (_, previous) => previous + 1);
            if (item.Post.Id == 2)
                throw new HttpRequestException("temporary failure", null, HttpStatusCode.BadGateway);
            return Task.FromResult(BulkDownloadOutcome.Saved);
        }
        var result = await BulkMediaDownload.RunAsync(BulkMediaDownload.FromPosts([Post(1), Post(2), Post(3)], Token),
            Save, null, Token, new DownloadRetry(new RetryTimeProvider()));
        result.ShouldBe(new BulkDownloadProgress(2, 0, 1));
        calls[1].ShouldBe(1);
        calls[2].ShouldBe(3);
        calls[3].ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Search_retries_same_cursor_and_honors_server_delay(HttpStatusCode status)
    {
        var calls = new List<int>();
        Task<NozomiPage> Fetch(int offset, CancellationToken token)
        {
            calls.Add(offset);
            if (calls.Count == 2)
                throw new DownloadHttpException("wait", status, TimeSpan.FromSeconds(17));
            return Task.FromResult(new NozomiPage([Post((uint)offset + 1)], offset + 1, offset == 0, null));
        }
        var time = new RetryTimeProvider();
        var items = await CollectAsync(BulkMediaDownload.FromSearch(Fetch, Token, new DownloadRetry(time)));
        items.Select(item => item.Post.Id).ShouldBe(new uint[] { 1, 2 });
        calls.ShouldBe(new[] { 0, 1, 1 });
        time.Delays.ShouldBe(new[] { TimeSpan.FromSeconds(17) });
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Excessive_retry_after_stops_without_waiting_or_ignoring_server_limit(HttpStatusCode status)
    {
        var calls = 0;
        var time = new RetryTimeProvider();
        Task<BulkDownloadOutcome> Save(BulkMediaItem item, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            throw new DownloadHttpException("long server pause", status, TimeSpan.FromMinutes(3));
        }
        var snapshots = new List<BulkDownloadProgress>();
        var error = await Should.ThrowAsync<DownloadHttpException>(() => BulkMediaDownload.RunAsync(
            BulkMediaDownload.FromPosts([Post(1), Post(2), Post(3)], Token), Save,
            new InlineProgress(snapshots.Add), Token, new DownloadRetry(time)));
        error.StatusCode.ShouldBe(status);
        calls.ShouldBeInRange(1, 2);
        time.Delays.ShouldBeEmpty();
        snapshots.ShouldAllBe(value => value.Failed == 0);
    }

    [Fact]
    public async Task Server_pause_blocks_other_operations_and_cancellation_interrupts_both()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var time = new RetryTimeProvider(autoAdvance: false);
        var retry = new DownloadRetry(time);
        var calls = 0;
        Task<int> Limited(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            throw new DownloadHttpException("rate limited", HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(30));
        }
        var first = retry.ExecuteAsync(Limited, cancellation.Token);
        await time.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var second = retry.ExecuteAsync(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(1);
        }, cancellation.Token);
        calls.ShouldBe(1);
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => first);
        await Should.ThrowAsync<OperationCanceledException>(() => second);
        calls.ShouldBe(1);
    }

    [Fact]
    public async Task User_cancellation_does_not_count_inflight_downloads_as_failures()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var snapshots = new List<BulkDownloadProgress>();
        async Task<BulkDownloadOutcome> Save(BulkMediaItem item, CancellationToken token)
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return BulkDownloadOutcome.Saved;
        }
        await Should.ThrowAsync<OperationCanceledException>(() => BulkMediaDownload.RunAsync(
            BulkMediaDownload.FromPosts([Post(1), Post(2)]), Save, new InlineProgress(snapshots.Add), cancellation.Token));
        snapshots.ShouldAllBe(value => value.Failed == 0);
    }

    [Fact]
    public async Task Page_errors_are_reported_after_already_completed_downloads()
    {
        var firstSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<NozomiPage> Fetch(int offset, CancellationToken token)
        {
            if (offset == 0)
                return new NozomiPage([Post(1)], 1, true, null);
            await firstSaved.Task.WaitAsync(token);
            throw new HttpRequestException("fixture page failure", null, HttpStatusCode.Forbidden);
        }
        var snapshots = new List<BulkDownloadProgress>();
        await Should.ThrowAsync<HttpRequestException>(() => BulkMediaDownload.RunAsync(
            BulkMediaDownload.FromSearch(Fetch, Token), (_, _) => Task.FromResult(BulkDownloadOutcome.Saved),
            new InlineProgress(value =>
            {
                snapshots.Add(value);
                if (value.Saved == 1)
                    firstSaved.TrySetResult();
            }), Token));
        snapshots.Last().ShouldBe(new BulkDownloadProgress(1, 0, 0));
    }

    private static NozomiPost Post(uint id, int mediaCount = 1)
    {
        var media = Enumerable.Range(0, mediaCount).Select(index =>
        {
            var url = new Uri($"https://fixture.invalid/{id}-{index}.webp");
            return new NozomiMedia(url, url, url, false, 1, 1, "webp");
        }).ToArray();
        return new NozomiPost(id, media, ["landscape"]);
    }

    private static async Task<List<BulkMediaItem>> CollectAsync(IAsyncEnumerable<BulkMediaItem> items)
    {
        var result = new List<BulkMediaItem>();
        await foreach (var item in items.WithCancellation(Token))
            result.Add(item);
        return result;
    }

    private sealed class InlineProgress(Action<BulkDownloadProgress> report) : IProgress<BulkDownloadProgress>
    {
        public void Report(BulkDownloadProgress value) => report(value);
    }

    private sealed class RetryTimeProvider(bool autoAdvance = true) : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;
        public System.Collections.Concurrent.ConcurrentQueue<TimeSpan> Delays { get; } = new();
        public TaskCompletionSource DelayStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Enqueue(dueTime);
            if (autoAdvance)
            {
                Interlocked.Add(ref _ticks, dueTime.Ticks);
                callback(state);
            }
            DelayStarted.TrySetResult();
            return new NoopTimer();
        }

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
