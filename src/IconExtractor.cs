using Godot;

namespace MI2Notifications;

public sealed record IconBitmapData(string CacheKey, int Width, int Height, byte[] BgraPixels);

/// <summary>
/// Extracts 64x64 BGRA pixel buffers from Godot <see cref="Texture2D"/> instances on the main thread
/// so they can be converted into Win32 HICONs on the background notification thread.
/// </summary>
public sealed class IconExtractor
{
    private const int IconSize = 64;
    private const int MaxCachedIcons = 96;

    private readonly Dictionary<string, IconBitmapData?> _cache = new(StringComparer.Ordinal);
    private readonly Queue<string> _fifoKeys = new();

    public IconBitmapData? Extract(Texture2D? texture)
    {
        if (texture == null || !GodotObject.IsInstanceValid(texture))
            return null;

        string key = !string.IsNullOrEmpty(texture.ResourcePath)
            ? texture.ResourcePath
            : $"tex_{texture.GetInstanceId()}";

        if (_cache.TryGetValue(key, out IconBitmapData? cached))
            return cached;

        IconBitmapData? result = ExtractCore(key, texture);
        Cache(key, result);
        return result;
    }

    private static IconBitmapData? ExtractCore(string key, Texture2D texture)
    {
        try
        {
            using Image? img = texture.GetImage();
            if (img == null || img.IsEmpty())
                return null;

            if (img.IsCompressed())
            {
                Error err = img.Decompress();
                if (err != Error.Ok)
                    return null;
            }

            if (img.GetFormat() != Image.Format.Rgba8)
                img.Convert(Image.Format.Rgba8);

            if (img.GetWidth() != IconSize || img.GetHeight() != IconSize)
                img.Resize(IconSize, IconSize, Image.Interpolation.Lanczos);

            byte[] rgba = img.GetData();
            if (rgba == null || rgba.Length < IconSize * IconSize * 4)
                return null;

            // Convert RGBA8 -> BGRA8 for Win32 32-bit DIB sections
            byte[] bgra = new byte[IconSize * IconSize * 4];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = rgba[i + 2];     // B
                bgra[i + 1] = rgba[i + 1]; // G
                bgra[i + 2] = rgba[i];     // R
                bgra[i + 3] = rgba[i + 3]; // A
            }

            return new IconBitmapData(key, IconSize, IconSize, bgra);
        }
        catch
        {
            return null;
        }
    }

    private void Cache(string key, IconBitmapData? value)
    {
        if (_cache.Count >= MaxCachedIcons && _fifoKeys.Count > 0)
        {
            string oldest = _fifoKeys.Dequeue();
            _cache.Remove(oldest);
        }

        _cache[key] = value;
        _fifoKeys.Enqueue(key);
    }
}
