using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using KinoshitaProductions.BooruNav.Boorus;

namespace KinoshitaProductions.BooruNav.Controls;

public sealed class BooruIconConverter : IValueConverter
{
    private static readonly Dictionary<string, Lazy<Bitmap>> Icons = new(StringComparer.OrdinalIgnoreCase)
    {
        ["safebooru.org"] = CreateIcon("safebooru"),
        ["gelbooru.com"] = CreateIcon("gelbooru"),
        ["nozomi.la"] = CreateIcon("nozomi"),
        ["hitomi.la"] = CreateIcon("hitomi"),
        ["rule34.xxx"] = CreateIcon("rule34"),
        ["api.rule34.xxx"] = CreateIcon("rule34")
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var host = (value as BooruSite)?.BaseUri.IdnHost ?? string.Empty;
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            host = host[4..];
        var known = Icons.TryGetValue(host, out var icon);
        return parameter as string == "fallback" ? !known : icon?.Value;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static Lazy<Bitmap> CreateIcon(string name) => new(() =>
    {
        using var stream = AssetLoader.Open(new Uri($"avares://KinoshitaProductions.BooruNav/Assets/Boorus/{name}.png"));
        return new Bitmap(stream);
    });
}
