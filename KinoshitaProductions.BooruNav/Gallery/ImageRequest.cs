using System;

namespace KinoshitaProductions.BooruNav.Gallery;

public sealed record ImageRequest(Uri Url, Uri? Fallback = null, int Width = 0, int Height = 0, bool AnimateGif = false,
    bool IsOriginal = false)
{
    /// <summary>The cover of the same post, kept on screen until this picture arrives.</summary>
    public Uri? Replaces { get; init; }
}
