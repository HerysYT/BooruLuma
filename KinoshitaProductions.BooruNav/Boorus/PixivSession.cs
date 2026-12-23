using System;

namespace KinoshitaProductions.BooruNav.Boorus;

public static class PixivSession
{
    public const string CookieName = "PHPSESSID";
    public static Uri LoginUri { get; } = new("https://accounts.pixiv.net/login?return_to=https%3A%2F%2Fwww.pixiv.net%2F");

    public static bool IsNavigationAllowed(Uri? uri) =>
        uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IdnHost is "accounts.pixiv.net" or "www.pixiv.net";

    public static string? ExtractCookie(string? cookieHeader)
    {
        if (string.IsNullOrWhiteSpace(cookieHeader))
            return null;
        foreach (var pair in cookieHeader.Split(';', StringSplitOptions.TrimEntries))
        {
            if (pair.StartsWith(CookieName + "=", StringComparison.Ordinal))
            {
                var value = pair[(CookieName.Length + 1)..];
                return IsValid(value) ? value : null;
            }
        }
        return null;
    }

    public static bool IsValid(string? value)
    {
        if (value is not { Length: > 0 and <= 512 })
            return false;
        foreach (var character in value)
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-'))
                return false;
        return true;
    }
}
