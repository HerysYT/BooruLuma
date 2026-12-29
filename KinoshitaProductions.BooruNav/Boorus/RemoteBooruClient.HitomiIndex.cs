using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed partial class RemoteBooruClient
{
    private const int HitomiNodeBytes = 464;
    private readonly SemaphoreSlim _hitomiIndexGate = new(1);
    private string? _hitomiCachedQuery;
    private uint[] _hitomiCachedIds = [];
    private DateTimeOffset _hitomiIndexLoadedAt;
    // Every album, the most read in the last year first.
    private const string HitomiPopularIndex = "popular/year-all.nozomi";

    private async Task<(uint[] Ids, bool HasMore, int? Total)> ReadHitomiIdsAsync(
        string query, int page, int pageSize, CancellationToken token)
    {
        var popular = PopularOrder.Take(ref query);
        var terms = (query ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (terms.Length > 8 || terms.Any(term => term.Length > 200 || term is "-" || term.Contains('/')))
            throw new ArgumentException("Use até oito termos válidos, separados por espaços.", nameof(query));

        long offset = (long)page * pageSize;
        if (terms.Length == 0)
            return await ReadHitomiIndexRangeAsync(popular ? HitomiPopularIndex : "index-all.nozomi", offset, pageSize, token).ConfigureAwait(false);
        if (HitomiReadyIndex(terms, popular) is { } path &&
            await ReadHitomiIndexRangeAsync(path, offset, pageSize, token).ConfigureAwait(false) is { Total: not null } ready)
            return ready;

        var normalized = string.Join(' ', terms) + (popular ? " " + PopularOrder.Term : "");
        await _hitomiIndexGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (page == 0 || _hitomiCachedQuery != normalized ||
                DateTimeOffset.UtcNow - _hitomiIndexLoadedAt > TimeSpan.FromMinutes(5))
            {
                uint[]? matching = null;
                var excluded = new List<uint[]>();
                string? version = null;
                long loadedIds = 0;
                var paths = terms.Select(term => HitomiNamespacePath(term.TrimStart('-'))).ToArray();
                if (paths.Contains(null))
                    version = await ReadHitomiIndexVersionAsync(token).ConfigureAwait(false);
                using var slots = new SemaphoreSlim(3);
                var lists = await Task.WhenAll(terms.Select(async (term, index) =>
                {
                    await slots.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        return paths[index] is { } namespacePath
                            ? await ReadHitomiWholeIndexAsync(namespacePath, token).ConfigureAwait(false)
                            : await ReadHitomiTextIdsAsync(term.TrimStart('-').Replace('_', ' '), version!, token).ConfigureAwait(false);
                    }
                    finally { slots.Release(); }
                })).ConfigureAwait(false);
                for (var index = 0; index < terms.Length; index++)
                {
                    bool exclude = terms[index].StartsWith('-');
                    var ids = lists[index];
                    loadedIds += ids.Length;
                    if (loadedIds * 4 > MaximumPayloadBytes * 2L)
                        throw new InvalidDataException("Os índices desta busca são muito grandes. Refine os termos.");
                    if (exclude)
                        excluded.Add(ids);
                    else if (matching is null)
                        matching = ids;
                    else
                    {
                        var included = ids.ToHashSet();
                        matching = matching.Where(included.Contains).ToArray();
                    }
                }

                matching ??= await ReadHitomiWholeIndexAsync("index-all.nozomi", token).ConfigureAwait(false);
                foreach (var ids in excluded)
                {
                    var removed = ids.ToHashSet();
                    matching = matching.Where(id => !removed.Contains(id)).ToArray();
                }
                if (popular)
                {
                    var wanted = matching.ToHashSet();
                    matching = (await ReadHitomiWholeIndexAsync(HitomiPopularIndex, token).ConfigureAwait(false))
                        .Where(wanted.Contains).Concat(matching).ToArray();
                }
                token.ThrowIfCancellationRequested();
                _hitomiCachedIds = matching.Distinct().ToArray();
                _hitomiCachedQuery = normalized;
                _hitomiIndexLoadedAt = DateTimeOffset.UtcNow;
            }

            var result = _hitomiCachedIds.Skip((int)Math.Min(offset, _hitomiCachedIds.Length)).Take(pageSize).ToArray();
            return (result, offset + result.Length < _hitomiCachedIds.Length, _hitomiCachedIds.Length);
        }
        finally { _hitomiIndexGate.Release(); }
    }

    // The site keeps every tag already split by language and sorted by reads, so these searches need only one small range.
    private static string? HitomiReadyIndex(string[] terms, bool popular)
    {
        if (terms.Any(term => term.StartsWith('-') || HitomiNamespacePath(term) is null))
            return null;
        var languages = terms.Where(term => term.StartsWith("language:", StringComparison.Ordinal)).ToArray();
        var others = terms.Except(languages).ToArray();
        if (languages.Length > 1 || others.Length > 1)
            return null;
        var language = languages.Length == 0 ? "all" : Uri.EscapeDataString(languages[0]["language:".Length..].Replace('_', ' '));
        if (others.Length == 0)
            return (popular ? "popular/year-" : "index-") + language + ".nozomi";
        var path = HitomiNamespacePath(others[0])![..^"all.nozomi".Length] + language + ".nozomi";
        var name = path.IndexOf('/') + 1;
        return popular ? path[..name] + "popular/year/" + path[name..] : path;
    }

    private static string? HitomiNamespacePath(string term)
    {
        int separator = term.IndexOf(':');
        if (separator < 0)
            return null;
        string area = term[..separator];
        string value = term[(separator + 1)..].Replace('_', ' ');
        if (value.Length == 0 || value.Contains(':') || value.Contains('/') || value.Contains('\\'))
            throw new ArgumentException("O filtro do Hitomi precisa de um valor válido.");
        string escaped = Uri.EscapeDataString(value);
        return area switch
        {
            "language" => "index-" + escaped + ".nozomi",
            "female" or "male" => "tag/" + area + ":" + escaped + "-all.nozomi",
            // The site shows parodies but stores them as series.
            "parody" => "series/" + escaped + "-all.nozomi",
            "artist" or "group" or "series" or "character" or "type" or "tag" =>
                area + "/" + escaped + "-all.nozomi",
            _ => throw new ArgumentException("Este filtro de busca do Hitomi não é suportado.")
        };
    }

    private async Task<(uint[] Ids, bool HasMore, int? Total)> ReadHitomiIndexRangeAsync(
        string path, long offset, int count, CancellationToken token)
    {
        long start = checked(offset * 4);
        using var request = HitomiRequest(path);
        request.Headers.Range = new RangeHeaderValue(start, checked(start + count * 4L - 1));
        request.Headers.AcceptEncoding.ParseAdd("identity");
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.RequestedRangeNotSatisfiable)
            return ([], false, null);
        response.EnsureSuccessStatusCode();
        byte[] bytes = await ReadPayloadAsync(response.Content, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range?.Unit != "bytes" || range.From != start || range.To is not long end ||
                range.Length is not long length || length % 4 != 0 || length / 4 > int.MaxValue ||
                end < start || end >= length || end - start + 1 != bytes.Length || bytes.Length > count * 4)
                throw new InvalidDataException("O Hitomi devolveu uma faixa de índice inválida.");
            return (DecodeHitomiIds(bytes), start + bytes.Length < length, (int)(length / 4));
        }
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException("O Hitomi devolveu uma resposta de índice inesperada.");
        var all = DecodeHitomiIds(bytes);
        var result = all.Skip((int)Math.Min(offset, all.Length)).Take(count).ToArray();
        return (result, offset + result.Length < all.Length, all.Length);
    }

    private async Task<uint[]> ReadHitomiWholeIndexAsync(string path, CancellationToken token)
    {
        using var request = HitomiRequest(path);
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return [];
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException("O Hitomi devolveu um índice incompleto.");
        return DecodeHitomiIds(await ReadPayloadAsync(response.Content, token).ConfigureAwait(false));
    }

    private async Task<string> ReadHitomiIndexVersionAsync(CancellationToken token)
    {
        using var request = HitomiRequest("galleriesindex/version");
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string version = Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, token).ConfigureAwait(false)).Trim();
        if (version.Length is < 1 or > 20 || version.Any(character => character is < '0' or > '9'))
            throw new InvalidDataException("O Hitomi devolveu uma versão de índice inválida.");
        return version;
    }

    private async Task<uint[]> ReadHitomiTextIdsAsync(string term, string version, CancellationToken token)
    {
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes(term))[..4];
        string prefix = "galleriesindex/galleries." + version;
        long address = 0;
        var visited = new HashSet<long>();
        for (int depth = 0; depth < 32; depth++)
        {
            if (!visited.Add(address))
                throw new InvalidDataException("O índice de busca do Hitomi contém um ciclo.");
            byte[] node = await ReadHitomiBytesAsync(prefix + ".index", address, HitomiNodeBytes, token).ConfigureAwait(false);
            int position = 0;
            int count = ReadHitomiInt32(node, ref position);
            if (count is < 0 or > 16)
                throw new InvalidDataException("O índice de busca do Hitomi contém um nó inválido.");
            var keys = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                int length = ReadHitomiInt32(node, ref position);
                if (length is < 1 or > 32 || position > node.Length - length)
                    throw new InvalidDataException("O índice de busca do Hitomi contém uma chave inválida.");
                keys[i] = node.AsSpan(position, length).ToArray();
                position += length;
            }
            int dataCount = ReadHitomiInt32(node, ref position);
            if (dataCount != count)
                throw new InvalidDataException("O índice de busca do Hitomi contém referências inválidas.");
            var references = new (long Offset, int Length)[count];
            for (int i = 0; i < count; i++)
                references[i] = (ReadHitomiInt64(node, ref position), ReadHitomiInt32(node, ref position));
            var children = new long[17];
            for (int i = 0; i < children.Length; i++)
                children[i] = ReadHitomiInt64(node, ref position);

            int selected = 0;
            while (selected < count && CompareHitomiKeys(key, keys[selected]) > 0)
                selected++;
            if (selected < count && CompareHitomiKeys(key, keys[selected]) == 0)
            {
                var reference = references[selected];
                if (reference.Offset < 0 || reference.Length is < 4 or > MaximumPayloadBytes)
                    throw new InvalidDataException("A busca do Hitomi excedeu o limite de carregamento.");
                byte[] data = await ReadHitomiBytesAsync(prefix + ".data", reference.Offset, reference.Length, token)
                    .ConfigureAwait(false);
                int cursor = 0;
                int idsCount = ReadHitomiInt32(data, ref cursor);
                if (idsCount < 0 || (long)idsCount * 4 + 4 != data.Length)
                    throw new InvalidDataException("O Hitomi devolveu resultados de busca incompletos.");
                var ids = DecodeHitomiIds(data.AsSpan(4));
                Array.Sort(ids);
                Array.Reverse(ids);
                return ids;
            }
            if (count == 0 || children[selected] == 0)
                return [];
            address = children[selected];
        }
        throw new InvalidDataException("O índice de busca do Hitomi excedeu a profundidade permitida.");
    }

    private async Task<byte[]> ReadHitomiBytesAsync(string path, long start, int count, CancellationToken token)
    {
        if (start < 0 || start > long.MaxValue - count)
            throw new InvalidDataException("O índice de busca do Hitomi contém um endereço inválido.");
        using var request = HitomiRequest(path);
        request.Headers.Range = new RangeHeaderValue(start, start + count - 1);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        byte[] bytes = await ReadPayloadAsync(response.Content, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range?.Unit != "bytes" || range.From != start || range.To != start + count - 1 ||
                range.Length is not long total || total <= range.To || bytes.Length != count)
                throw new InvalidDataException("O Hitomi devolveu uma faixa de busca inválida.");
            return bytes;
        }
        if (response.StatusCode != HttpStatusCode.OK || bytes.Length < start + count)
            throw new InvalidDataException("O Hitomi devolveu um índice de busca incompleto.");
        return bytes.AsSpan((int)start, count).ToArray();
    }

    private static int CompareHitomiKeys(byte[] key, byte[] candidate)
    {
        int length = Math.Min(key.Length, candidate.Length);
        return key.AsSpan(0, length).SequenceCompareTo(candidate.AsSpan(0, length));
    }

    private static uint[] DecodeHitomiIds(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length % 4 != 0)
            throw new InvalidDataException("O índice do Hitomi foi recebido incompleto.");
        var ids = new uint[bytes.Length / 4];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(i * 4, 4));
            if (ids[i] == 0)
                throw new InvalidDataException("O índice do Hitomi contém uma galeria inválida.");
        }
        return ids;
    }

    private static int ReadHitomiInt32(byte[] data, ref int position)
    {
        if (position > data.Length - 4)
            throw new InvalidDataException("O índice de busca do Hitomi foi recebido incompleto.");
        int value = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(position, 4));
        position += 4;
        return value;
    }

    private static long ReadHitomiInt64(byte[] data, ref int position)
    {
        if (position > data.Length - 8)
            throw new InvalidDataException("O índice de busca do Hitomi foi recebido incompleto.");
        long value = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(position, 8));
        position += 8;
        if (value < 0)
            throw new InvalidDataException("O índice de busca do Hitomi contém um endereço inválido.");
        return value;
    }
}
