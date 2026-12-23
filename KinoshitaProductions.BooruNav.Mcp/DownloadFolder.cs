using System.Text;
using Microsoft.Win32;

namespace KinoshitaProductions.BooruNav.Mcp;

/// <summary>Shares the download folder chosen in the app, stored as an Avalonia desktop bookmark.</summary>
internal static class DownloadFolder
{
    private static readonly byte[] Header = Encoding.ASCII.GetBytes("ava.v1.bcl\0\0\0\0\0\0");

    public static string Encode(string path) => Convert.ToBase64String([.. Header, .. Encoding.UTF8.GetBytes(path)]);

    public static string? Decode(string bookmark)
    {
        var bytes = new byte[bookmark.Length];
        return Convert.TryFromBase64String(bookmark.Trim(), bytes, out var length) && length > Header.Length &&
            bytes.AsSpan().StartsWith(Header) ? Encoding.UTF8.GetString(bytes, Header.Length, length - Header.Length) : null;
    }

    public static string Read(string settings)
    {
        var chosen = File.Exists(settings) ? Decode(File.ReadAllText(settings)) : null;
        // Same fallback as the app: a missing folder means the system Downloads folder.
        return chosen is not null && Directory.Exists(chosen) ? chosen : SystemDownloads();
    }

    public static void Write(string settings, string folder)
    {
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        var temporary = settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, Encode(folder));
        File.Move(temporary, settings, overwrite: true);
    }

    private static string SystemDownloads() =>
        (OperatingSystem.IsWindows() ? Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
            "{374DE290-123F-4565-9164-39C4925E467B}", null) as string : null)
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
}
