using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Gallery;

namespace KinoshitaProductions.BooruNav.Media;

public sealed class MediaDownloader
{
    private static readonly object CommitLock = new();
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private readonly HttpClient _client;

    public MediaDownloader(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    public async Task DownloadAsync(Uri source, string path, IProgress<double?>? progress = null,
        CancellationToken cancellationToken = default, bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!source.IsAbsoluteUri || (source.Scheme != Uri.UriSchemeHttps && source.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("O endereço do arquivo precisa usar HTTP ou HTTPS.", nameof(source));

        var destination = ResolveDestination(path);
        if (Ugoira.Is(source))
        {
            await DownloadUgoiraAsync(source, destination, progress, cancellationToken, overwrite).ConfigureAwait(false);
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var retryAfter = response.Headers.RetryAfter;
            throw new DownloadHttpException($"O servidor respondeu com HTTP {(int)response.StatusCode}.",
                response.StatusCode, retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow);
        }
        if (response.StatusCode == HttpStatusCode.PartialContent || response.Content.Headers.ContentRange != null)
            throw new IncompleteDownloadException("O servidor retornou somente parte do arquivo.");
        if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json" or "application/problem+json")
            throw new InvalidDataException("O endereço da mídia retornou uma página ou mensagem de erro.");

        // Encoded responses may be decoded by the configured HTTP handler before reaching this stream.
        var expectedLength = response.Content.Headers.ContentEncoding.Count == 0
            ? response.Content.Headers.ContentLength
            : null;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await SaveAsync(input, destination, expectedLength, progress, cancellationToken, overwrite, response.Dispose)
            .ConfigureAwait(false);
    }

    private async Task DownloadUgoiraAsync(Uri source, string destination, IProgress<double?>? progress,
        CancellationToken token, bool overwrite)
    {
        var zip = Path.Combine(Path.GetTempPath(), $"boorunav-{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadAsync(new Uri(source.GetLeftPart(UriPartial.Query)), zip, progress, token).ConfigureAwait(false);
            progress?.Report(null);
            var frames = await File.ReadAllBytesAsync(zip, token).ConfigureAwait(false);
            var animation = await Task.Run(() => Ugoira.ToWebP(frames, Ugoira.Delays(source), token), token).ConfigureAwait(false);
            using var stream = new MemoryStream(animation, writable: false);
            await SaveCachedAsync(stream, destination, progress, token, overwrite).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(zip); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public Task SaveCachedAsync(Stream source, string path, IProgress<double?>? progress = null,
        CancellationToken cancellationToken = default, bool overwrite = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || !source.CanSeek)
            throw new ArgumentException("O arquivo em cache precisa permitir leitura e acesso ao tamanho.", nameof(source));
        return SaveAsync(source, ResolveDestination(path), source.Length - source.Position, progress, cancellationToken, overwrite);
    }

    private static string ResolveDestination(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var destination = Path.GetFullPath(path);
        if (string.IsNullOrEmpty(Path.GetFileName(destination)))
            throw new ArgumentException("Escolha um nome de arquivo para salvar.", nameof(path));
        return destination;
    }

    private static async Task SaveAsync(Stream input, string destination, long? expectedLength, IProgress<double?>? progress,
        CancellationToken cancellationToken, bool overwrite, Action? releaseResponse = null)
    {
        var directory = Path.GetDirectoryName(destination)!;
        var temporaryPath = Path.Combine(directory, $".boorunav-{Guid.NewGuid():N}.part");
        var ownsTemporaryFile = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsTemporaryFile = true;
                progress?.Report(expectedLength > 0 ? 0 : null);
                var buffer = new byte[81920];
                using var readDeadline = releaseResponse is null ? null :
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                long received = 0;
                int lastPercentage = 0;
                int count;
                while ((count = await ReadAsync(input, buffer, readDeadline, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    received += count;
                    if (expectedLength.HasValue && received > expectedLength.Value)
                        throw new InvalidDataException("O tamanho recebido não corresponde ao arquivo solicitado.");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    if (progress is not null && expectedLength > 0)
                    {
                        int percentage = (int)(received * 100.0 / expectedLength.Value);
                        if (percentage > lastPercentage && percentage < 100)
                        {
                            progress.Report(percentage / 100.0);
                            lastPercentage = percentage;
                        }
                    }
                }

                if (received == 0)
                    throw TransferLengthError("O servidor retornou um arquivo vazio.", readDeadline is not null);
                if (expectedLength.HasValue && received != expectedLength.Value)
                    throw TransferLengthError("O download foi interrompido antes de receber o arquivo completo.", readDeadline is not null);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            releaseResponse?.Invoke();
            // Report before committing so a failing observer cannot turn a completed replacement into a failure.
            progress?.Report(1);
            // Windows can deny concurrent replacements of the same destination, even with independent source files.
            lock (CommitLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporaryPath, destination, overwrite);
            }
        }
        finally
        {
            if (ownsTemporaryFile)
            {
                // A cleanup failure must not replace the original network, disk, or cancellation exception.
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static Exception TransferLengthError(string message, bool fromNetwork) =>
        fromNetwork ? new IncompleteDownloadException(message) : new InvalidDataException(message);

    private static async ValueTask<int> ReadAsync(Stream input, Memory<byte> buffer,
        CancellationTokenSource? deadline, CancellationToken cancellationToken)
    {
        if (deadline is null)
            return await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

        deadline.CancelAfter(ReadTimeout);
        try
        {
            return await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new IncompleteDownloadException("O servidor demorou demais para enviar dados.", error);
        }
        catch (IOException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IncompleteDownloadException("A conexão caiu enquanto o arquivo era recebido.", error);
        }
        finally
        {
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }
}
