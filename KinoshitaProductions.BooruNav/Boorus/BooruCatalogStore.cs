using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KinoshitaProductions.BooruNav.Boorus;

public sealed record BooruCatalogState(string? SelectedId, IReadOnlyList<BooruSite> SavedSites);

public interface IBooruKeyProtector
{
    string Protect(string key);
    string? Unprotect(string protectedKey);
}

public sealed class BooruCatalogStore
{
    private readonly string _path;
    private readonly IBooruKeyProtector? _keyProtector;
    public static bool CanPersistApiKeys => OperatingSystem.IsWindows();
    public bool CanStoreApiKeys => _keyProtector is not null || CanPersistApiKeys;

    public BooruCatalogStore(string path, IBooruKeyProtector? keyProtector = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _keyProtector = keyProtector;
    }

    public Task<BooruCatalogState> LoadAsync(CancellationToken cancellationToken = default) =>
        _keyProtector is null ? LoadCatalogAsync(cancellationToken) :
            Task.Run(() => LoadCatalogAsync(cancellationToken), cancellationToken);

    private async Task<BooruCatalogState> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        using var lease = await AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveAsync(BooruCatalogState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        Validate(state);
        // Snapshot caller-owned collections before yielding to another update.
        var snapshot = state with { SavedSites = state.SavedSites.ToArray() };
        await (_keyProtector is null ? SaveCatalogAsync(snapshot, cancellationToken) :
            Task.Run(() => SaveCatalogAsync(snapshot, cancellationToken), cancellationToken)).ConfigureAwait(false);
    }

    private async Task SaveCatalogAsync(BooruCatalogState snapshot, CancellationToken cancellationToken)
    {
        using var lease = await AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        // Refuse to overwrite corrupt data or an unsupported future version.
        await ReadAsync(cancellationToken).ConfigureAwait(false);
        var document = new CatalogDocument(1, snapshot.SelectedId, snapshot.SavedSites.Select(site =>
            new SavedSite(site.Name, site.BaseUri, site.Engine, site.UserId,
                CanStoreApiKeys && !string.IsNullOrEmpty(site.ApiKey) ? ProtectKey(site.ApiKey) : null,
                JsonSerializer.SerializeToElement(Enum.IsDefined(site.Rating) ? site.Rating : ContentRating.All),
                JsonSerializer.SerializeToElement(ValidVisibleRatings(site.VisibleRatings)),
                CanStoreApiKeys && site is { Engine: BooruEngine.Pixiv, PixivSessionToken: { } pixivSession }
                    ? ProtectKey(pixivSession) : null)).ToArray());
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, document, cancellationToken: cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(_path))
                File.Replace(temporary, _path, null);
            else
                File.Move(temporary, _path);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<BooruCatalogState> ReadAsync(CancellationToken token)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous);
        }
        catch (FileNotFoundException) { return new(null, Array.Empty<BooruSite>()); }
        await using (stream)
        {
            if (stream.Length > 4 * 1024 * 1024)
                throw new InvalidDataException("O catálogo de boorus excede o tamanho permitido.");
            CatalogDocument document;
            try
            {
                document = await JsonSerializer.DeserializeAsync<CatalogDocument>(stream, cancellationToken: token)
                    .ConfigureAwait(false) ?? throw new InvalidDataException("O catálogo de boorus está vazio.");
            }
            catch (JsonException)
            {
                throw new InvalidDataException("Não foi possível ler o catálogo de boorus. O arquivo original foi preservado.");
            }
            if (document.Version != 1 || document.Sites is null || document.Sites.Length > 128 || document.Sites.Any(site => site is null))
                throw new InvalidDataException("A versão ou o conteúdo do catálogo de boorus é inválido.");
            // Retire only the exact source shipped in the experimental APKs.
            var retired = document.Sites.Where(IsRetiredExperimentalSource).ToArray();
            var selectedId = retired.Any(site => site.BaseUri.AbsoluteUri == document.SelectedId)
                ? null : document.SelectedId;
            var sites = document.Sites.Where(site => !IsRetiredExperimentalSource(site))
                .Select(site => new BooruSite(site.Name, site.BaseUri, site.Engine,
                site.UserId, string.IsNullOrEmpty(site.ProtectedApiKey) ? null : UnprotectKey(site.ProtectedApiKey))
                {
                    Rating = ReadRating(site.Rating), VisibleRatings = ReadVisibleRatings(site.VisibleRatings),
                    PixivSessionToken = site.Engine == BooruEngine.Pixiv && site.BaseUri == BooruSite.Pixiv.BaseUri &&
                        site.ProtectedPixivSession is { Length: > 0 } session ? UnprotectKey(session) : null
                }).ToArray();
            var state = new BooruCatalogState(selectedId, sites);
            Validate(state);
            // Keep existing IDs for saved selections, favorites and credentials while updating known API engines.
            return state with { SavedSites = sites.Select(site => BooruSite.KnownFor(site.BaseUri) is { } known &&
                (known.Engine is BooruEngine.E621 or BooruEngine.Moebooru || known == BooruSite.Rule34)
                ? site with { Engine = known.Engine } : site).ToArray() };
        }
    }

    private static bool IsRetiredExperimentalSource(SavedSite site)
    {
        var uri = site.BaseUri;
        return (int)site.Engine == 7 && uri is { IsAbsoluteUri: true } &&
            uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            uri.AbsolutePath == "/" && uri.Query.Length == 0 &&
            uri.Fragment.Length == 0 && uri.UserInfo.Length == 0 &&
            uri.IdnHost is "sankaku.app" or "www.sankaku.app" or "chan.sankakucomplex.com";
    }

    private async Task<FileStream> AcquireLockAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33)
            {
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(15))
                    throw new IOException("O catálogo está sendo usado por outra instância. Tente novamente.");
                await Task.Delay(50, token).ConfigureAwait(false);
            }
        }
    }

    private static void Validate(BooruCatalogState state)
    {
        if (state.SavedSites is null || state.SavedSites.Count > 128 ||
            state.SelectedId is { Length: > 2048 })
            throw new InvalidDataException("O catálogo de boorus é inválido.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in state.SavedSites)
        {
            if (site is null || string.IsNullOrWhiteSpace(site.Name) || site.Name.Length > 100 ||
                site.BaseUri is null || !site.BaseUri.IsAbsoluteUri || site.BaseUri.AbsoluteUri.Length > 2048 ||
                !BooruSite.TryParseBaseUri(site.BaseUri.AbsoluteUri, out var normalized) ||
                normalized != site.BaseUri || !Enum.IsDefined(site.Engine) ||
                site.UserId is { Length: > 256 } || site.ApiKey is { Length: > 4096 } || !ids.Add(site.Id))
                throw new InvalidDataException("O catálogo contém um booru inválido ou duplicado.");
            if (site.PixivSessionToken is not null && (site.Engine != BooruEngine.Pixiv ||
                site.BaseUri != BooruSite.Pixiv.BaseUri || !PixivSession.IsValid(site.PixivSessionToken)))
                throw new InvalidDataException("A sessão do Pixiv é inválida.");
        }
    }

    private static ContentRating ReadRating(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) &&
            Enum.IsDefined((ContentRating)number))
            return (ContentRating)number;
        if (value.ValueKind == JsonValueKind.String &&
            Enum.TryParse<ContentRating>(value.GetString(), ignoreCase: true, out var named) && Enum.IsDefined(named))
            return named;
        return ContentRating.All;
    }

    private static ContentRatingFilter? ReadVisibleRatings(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? ValidVisibleRatings((ContentRatingFilter)number)
            : null;

    private static ContentRatingFilter? ValidVisibleRatings(ContentRatingFilter? value) =>
        value.HasValue && (value.Value & ~ContentRatingFilter.All) == 0 ? value : null;

    private string ProtectKey(string key) => _keyProtector is null ? ProtectWithDpapi(key) : _keyProtector.Protect(key);

    private string? UnprotectKey(string value) => _keyProtector is not null
        ? _keyProtector.Unprotect(value)
        : CanPersistApiKeys ? UnprotectWithDpapi(value) : null;

    private static string ProtectWithDpapi(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        try { return Convert.ToBase64String(Transform(bytes, protect: true)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string UnprotectWithDpapi(string value)
    {
        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(value); }
        catch (FormatException) { throw new InvalidDataException("A chave protegida do booru está inválida."); }
        var bytes = Transform(encrypted, protect: false);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Transform(byte[] bytes, bool protect)
    {
        var input = new DataBlob { Length = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        var output = default(DataBlob);
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            // UI_FORBIDDEN and no LOCAL_MACHINE flag bind the secret to the current Windows user.
            bool success = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!success)
                throw new CryptographicException("Não foi possível acessar a chave protegida deste usuário do Windows.");
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, output.Length);
            return result;
        }
        finally
        {
            for (var index = 0; index < input.Length; index++) Marshal.WriteByte(input.Data, index, 0);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero)
            {
                for (var index = 0; index < output.Length; index++) Marshal.WriteByte(output.Data, index, 0);
                LocalFree(output.Data);
            }
        }
    }

    private sealed record CatalogDocument(int Version, string? SelectedId, SavedSite[] Sites);
    private sealed record SavedSite(string Name, Uri BaseUri, BooruEngine Engine, string? UserId,
        string? ProtectedApiKey, JsonElement Rating = default, JsonElement VisibleRatings = default,
        string? ProtectedPixivSession = null);

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
