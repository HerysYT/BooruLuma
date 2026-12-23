using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Boorus;

/// <summary>The artist is known, but every Pixiv account they had was closed.</summary>
public sealed class PixivArtistUnavailableException : Exception
{
    public PixivArtistUnavailableException() : base("A conta deste artista não está mais disponível no Pixiv.") { }
}

public sealed partial class RemoteBooruClient
{
    internal const string PixivArtistPrefix = "artist:";
    // The account each plain search belongs to. Null means that it is a search for tags.
    private readonly ConcurrentDictionary<string, uint?> _pixivArtistQueries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, uint> _pixivAccounts = new(StringComparer.Ordinal);

    private async Task<NozomiPage> SearchPixivWorksAsync(string query, bool popular, int page, string? session,
        ContentRatingFilter selection, CancellationToken token)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        var hidden = terms.Where(term => term.StartsWith("-" + PixivArtistPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(term => PixivArtists.Key(ArtistTerm(term[1..]).Tag)).ToHashSet(StringComparer.Ordinal);
        var artist = terms.FirstOrDefault(term => term.Length > PixivArtistPrefix.Length &&
            term.StartsWith(PixivArtistPrefix, StringComparison.OrdinalIgnoreCase));
        if (artist is not null || hidden.Count > 0)
        {
            terms.RemoveAll(term => term == artist || term.StartsWith("-" + PixivArtistPrefix, StringComparison.OrdinalIgnoreCase));
            query = string.Join(' ', terms);
        }

        var result = artist is not null ? await SearchPixivArtistAsync(artist, query, page, session, selection, token).ConfigureAwait(false)
            : query.Length == 0 ? await ReadPixivRankingsAsync(page, session, selection, token).ConfigureAwait(false)
            : await SearchPixivTextAsync(query, popular, page, session, selection, token).ConfigureAwait(false);
        return hidden.Count == 0 ? result : result with
        {
            Posts = result.Posts.Where(post => post.ArtistTag is not { } tag || !hidden.Contains(tag)).ToArray()
        };
    }

    /// <summary>Splits "artist:name#123" into the tag and the account it was picked from.</summary>
    internal static (string Tag, uint? Account) ArtistTerm(string term)
    {
        var mark = term.LastIndexOf('#');
        return mark > PixivArtistPrefix.Length && term.StartsWith(PixivArtistPrefix, StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(term.AsSpan(mark + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? (term[..mark], id) : (term, null);
    }

    // The profile has no tag search for guests, so the other tags filter its works here.
    private async Task<NozomiPage> SearchPixivArtistAsync(string artist, string tags, int page, string? session,
        ContentRatingFilter selection, CancellationToken token)
    {
        var (tag, account) = ArtistTerm(artist);
        var name = tag[PixivArtistPrefix.Length..];
        if (account is null && _pixivAccounts.TryGetValue(PixivArtists.Key(name), out var known))
            account = known;
        var result = await ReadAsync().ConfigureAwait(false);
        if (tags.Length == 0 || result.Posts.Count == 0)
            return result;
        var word = await PixivWordAsync(tags, session, token).ConfigureAwait(false);
        return result with { Posts = result.Posts.Where(post => MatchesPixivWord(word, post.Tags)).ToArray(), TotalCount = null };

        async Task<NozomiPage> ReadAsync()
        {
            if (account is { } id)
                return await ReadPixivAccountsAsync(name, [id], page, session, selection, token).ConfigureAwait(false);
            Exception? failure = null;
            try
            {
                if ((await FindPixivArtistAsync(name, token).ConfigureAwait(false))?.Accounts is { Length: > 0 } listed)
                    return await ReadPixivAccountsAsync(name, listed, page, session, selection, token).ConfigureAwait(false);
            }
            catch (Exception error) when (IsArtistListFailure(error, token))
            {
                failure = error;
            }
            // The list does not know everyone.
            var accounts = await FindPixivAccountsAsync(name, session, token).ConfigureAwait(false);
            if (accounts.Length > 0)
                return await ReadPixivAccountsAsync(name, accounts, page, session, selection, token).ConfigureAwait(false);
            if (failure is not null)
                ExceptionDispatchInfo.Throw(failure);
            return new NozomiPage([], page + 1, false, 0);
        }
    }

    private static bool IsArtistListFailure(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is HttpRequestException or System.IO.InvalidDataException or JsonException or OperationCanceledException;

    /// <summary>Asks Pixiv itself who has this name. Only signed-in browsers can search its artists.
    /// Guests still find those who write their own name on their works.</summary>
    private async Task<uint[]> FindPixivAccountsAsync(string name, string? session, CancellationToken token)
    {
        var word = Uri.EscapeDataString(name.Replace('_', ' '));
        if (session is not null)
        {
            using var request = CreatePixivRequest($"search/users?nick={word}&s_mode=s_usr&i=1&comment=&p=1", session);
            request.Headers.Accept.Clear();
            request.Headers.Accept.ParseAdd("text/html");
            using var response = await SendAsync(request, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && PixivArtists.ParseUserSearch(
                Encoding.UTF8.GetString(await ReadPayloadAsync(response.Content, token).ConfigureAwait(false)), name) is { Length: > 0 } users)
                return users;
        }
        // In the tags first, then in the title and caption.
        foreach (var place in new[] { "s_tag", "s_tc" })
        {
            using var document = await ReadPixivJsonAsync(
                $"ajax/search/artworks/{word}?word={word}&order=date_d&mode=all&p=1&s_mode={place}&type=all&lang=en",
                session, true, token).ConfigureAwait(false);
            var found = document is null ? [] : PixivBody(document.RootElement).GetProperty("illustManga").GetProperty("data").EnumerateArray()
                .Where(item => PixivArtists.IsSameName(JsonString(item, "userName"), name))
                .Select(item => uint.TryParse(JsonString(item, "userId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0).Distinct().Take(5).ToArray();
            if (found.Length > 0)
                return found;
        }
        return [];
    }

    private async Task<NozomiPage> ReadPixivAccountsAsync(string name, uint[] accounts, int page, string? session,
        ContentRatingFilter selection, CancellationToken token)
    {
        if (await ReadFirstAsync(accounts).ConfigureAwait(false) is { } works)
            return works;
        foreach (var account in accounts)
        {
            using var profile = await ReadPixivJsonAsync(FormattableString.Invariant($"ajax/user/{account}?lang=en"), session, true, token)
                .ConfigureAwait(false);
            if (profile is not null && profile.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.False)
                return new NozomiPage([], page + 1, false, 0);
        }
        // The artist may have moved to another account.
        var others = await FindPixivAccountsAsync(name, session, token).ConfigureAwait(false);
        return await ReadFirstAsync(others.Except(accounts)).ConfigureAwait(false) ?? throw new PixivArtistUnavailableException();

        async Task<NozomiPage?> ReadFirstAsync(IEnumerable<uint> candidates)
        {
            foreach (var account in candidates)
            {
                var result = await ReadPixivUserAsync(account, page, session, selection, token).ConfigureAwait(false);
                if (result.TotalCount is not > 0)
                    continue;
                _pixivAccounts[PixivArtists.Key(name)] = account;
                return result;
            }
            return null;
        }
    }

    /// <summary>A search for tags, unless the text is the name of an artist and not a tag: "Motylek".</summary>
    private async Task<NozomiPage> SearchPixivTextAsync(string query, bool popular, int page, string? session,
        ContentRatingFilter selection, CancellationToken token)
    {
        if (_pixivArtistQueries.TryGetValue(query, out var account))
            return account is { } known ? await ReadPixivUserAsync(known, page, session, selection, token).ConfigureAwait(false)
                : await SearchPixivTagsAsync(query, popular, page, session, selection, token).ConfigureAwait(false);

        PixivArtist? artist = null;
        var resolved = true;
        if (CouldBePixivArtist(query))
            try { artist = await FindPixivArtistAsync(query, token).ConfigureAwait(false); }
            catch (Exception error) when (IsArtistListFailure(error, token))
            {
                // Without the list of artists the text is still searched as a tag.
                resolved = false;
            }
        if (artist is { Accounts.Length: > 0 } && PixivArtists.Key(artist.Name) == PixivArtists.Key(query) &&
            await ReadArtistAsync(artist).ConfigureAwait(false) is { } works)
            return works;
        var result = await SearchPixivTagsAsync(query, popular, page, session, selection, token).ConfigureAwait(false);
        // Anyone can have a common word as another name, so that counts only when no tag matches.
        if (artist is { Accounts.Length: > 0 } && result.TotalCount is 0 && await ReadArtistAsync(artist).ConfigureAwait(false) is { } other)
            return other;
        // Pixiv has someone with almost any name, so ask it only when the text is not a tag.
        if (result.TotalCount is 0 && CouldBePixivArtist(query) &&
            await FindPixivAccountsAsync(query, session, token).ConfigureAwait(false) is { Length: > 0 } accounts &&
            await ReadArtistAsync(new PixivArtist(query, [], accounts)).ConfigureAwait(false) is { } named)
            return named;
        if (resolved)
            Remember(null);
        return result;

        async Task<NozomiPage?> ReadArtistAsync(PixivArtist found)
        {
            var read = await ReadPixivAccountsAsync(found.Name, found.Accounts, page, session, selection, token).ConfigureAwait(false);
            if (read.TotalCount is not > 0)
                return null;
            Remember(_pixivAccounts[PixivArtists.Key(found.Name)]);
            return read;
        }

        void Remember(uint? value)
        {
            if (_pixivArtistQueries.Count > 200)
                _pixivArtistQueries.Clear();
            _pixivArtistQueries[query] = value;
        }
    }

    private static bool CouldBePixivArtist(string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return query.Length is >= 2 and <= 60 && words.Length <= 4 && query.IndexOfAny([':', '"', '*', '|', '/']) < 0 &&
            words.All(word => word[0] is not ('-' or '(') && word != "OR") && !TagNames.IsKnown(string.Join('_', words)) && !words.All(TagNames.IsKnown);
    }

    private async Task<PixivArtist?> FindPixivArtistAsync(string name, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        using var request = new HttpRequestMessage(HttpMethod.Get, PixivArtists.AnyName(name));
        request.Headers.UserAgent.ParseAdd(NozomiClient.UserAgent);
        using var response = await SendAsync(request, deadline.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Não foi possível procurar o artista.", null, response.StatusCode);
        var key = PixivArtists.Key(name);
        var found = PixivArtists.Parse(await ReadPayloadAsync(response.Content, deadline.Token).ConfigureAwait(false));
        return found.FirstOrDefault(artist => PixivArtists.Key(artist.Name) == key) ??
            found.Where(artist => artist.OtherNames.Any(other => PixivArtists.Key(other) == key)).OrderByDescending(artist => artist.Accounts.Length > 0).FirstOrDefault();
    }

    /// <summary>Applies a search written by <see cref="PixivWordAsync"/> to the tags of one work, matching parts of tags as Pixiv does.</summary>
    internal static bool MatchesPixivWord(string word, IReadOnlyList<string> tags) => PixivTokens().Matches(word).All(match =>
    {
        var text = match.Value;
        if (text.Length > 1 && text[0] == '-')
            return !tags.Contains(text[1..], StringComparer.OrdinalIgnoreCase);
        var names = text[0] == '(' && text[^1] == ')' ? text[1..^1].Split(" OR ") : [text];
        return names.Any(name => tags.Any(tag => tag.Contains(name, StringComparison.OrdinalIgnoreCase)));
    });

    [GeneratedRegex(@"\([^()]* OR [^()]*\)|\S+")]
    private static partial Regex PixivTokens();
}
