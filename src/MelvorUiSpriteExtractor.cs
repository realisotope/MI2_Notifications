using GamesByMalcs.Melvor2.GameMenus;
using GamesByMalcs.Melvor2.GameMenus.PauseOverlay;
using Godot;
using MelvorModLoader;

namespace MI2Notifications;

/// <summary>
/// Extracted RGBA8 pixel data and 9-slice margins from a Godot <see cref="StyleBoxTexture"/>.
/// </summary>
public sealed record NineSliceSprite(
    int Width,
    int Height,
    byte[] RgbaPixels,
    int MarginLeft,
    int MarginTop,
    int MarginRight,
    int MarginBottom,
    float ModR,
    float ModG,
    float ModB,
    float ModA,
    string SourcePath = "");

/// <summary>
/// Native Melvor Idle 2 UI sprites extracted from <see cref="SettingsPanel"/>
/// (dark weathered notched card, parchment-tinted variant, and red close button).
/// </summary>
public sealed class MelvorToastSkin
{
    public NineSliceSprite? OuterFrame { get; init; }
    public NineSliceSprite? ParchmentPanel { get; init; }
    public NineSliceSprite? CloseButton { get; init; }
    public byte TitleR { get; init; } = 0x1F;
    public byte TitleG { get; init; } = 0x15;
    public byte TitleB { get; init; } = 0x0B;
}

/// <summary>
/// Extracts Melvor Idle 2's native weathered notched card and red close button sprites
/// from <see cref="SettingsPanel"/> on Godot's main thread, and derives the matching light parchment variant.
/// </summary>
public sealed class MelvorUiSpriteExtractor
{
    private readonly Action<string> _log;
    private MelvorToastSkin? _cached;

    public MelvorUiSpriteExtractor(Action<string> log)
    {
        _log = log;
    }

    public MelvorToastSkin? TryExtract()
    {
        if (_cached != null)
            return _cached;

        GameView? gameView = GameAccess.FindGameView();
        if (gameView == null || !GodotObject.IsInstanceValid(gameView))
            return null;

        var pauseMenu = gameView.Get(GameView.PropertyName.PauseOverlay).As<PauseMenu>();
        var settingsPanel = pauseMenu != null && GodotObject.IsInstanceValid(pauseMenu)
            ? pauseMenu.Get(PauseMenu.PropertyName.Settings).As<SettingsPanel>()
            : null;

        if (settingsPanel == null || !GodotObject.IsInstanceValid(settingsPanel))
            return null;

        // 1. Weathered notched dark card from SettingsPanel
        PanelContainer outerSource = settingsPanel;
        if (outerSource.GetThemeStylebox("panel") is not StyleBoxTexture)
        {
            PanelContainer? texturedOuter = FindFirstPanelWithTexture(settingsPanel);
            if (texturedOuter != null)
                outerSource = texturedOuter;
        }
        NineSliceSprite? darkSprite = ExtractStyleBox(outerSource.GetThemeStylebox("panel"));
        if (darkSprite == null)
            return null;

        // 2. Light parchment variant with the exact same notched Melvor sprite shape & shading
        NineSliceSprite parchmentSprite = CreateParchmentVariant(darkSprite);

        // 3. Red ribbon Close button
        Button? closeBtn = settingsPanel.CloseButton;
        NineSliceSprite? closeSprite = closeBtn != null && GodotObject.IsInstanceValid(closeBtn)
            ? ExtractStyleBox(closeBtn.GetThemeStylebox("normal"))
            : null;

        _cached = new MelvorToastSkin
        {
            OuterFrame = darkSprite,
            ParchmentPanel = parchmentSprite,
            CloseButton = closeSprite
        };

        _log($"Loaded Melvor toast skin: Card={FormatSprite(darkSprite)}, Close={FormatSprite(closeSprite)}.");
        return _cached;
    }

    /// <summary>
    /// Recolors Melvor's native dark weathered notched sprite into Melvor's warm light parchment
    /// palette while preserving 100% of its exact notched shape, alpha edges, and surface shading.
    /// </summary>
    private static NineSliceSprite CreateParchmentVariant(NineSliceSprite dark)
    {
        byte[] src = dark.RgbaPixels;
        byte[] dst = new byte[src.Length];

        // Sample luminance range of opaque pixels to map shading smoothly onto parchment tones
        float minLum = 1f;
        float maxLum = 0f;
        for (int i = 0; i < src.Length; i += 4)
        {
            float a = (src[i + 3] / 255f) * dark.ModA;
            if (a < 0.8f)
                continue;

            float r = (src[i] / 255f) * dark.ModR;
            float g = (src[i + 1] / 255f) * dark.ModG;
            float b = (src[i + 2] / 255f) * dark.ModB;
            float lum = r * 0.299f + g * 0.587f + b * 0.114f;
            if (lum < minLum) minLum = lum;
            if (lum > maxLum) maxLum = lum;
        }

        float span = Math.Max(0.05f, maxLum - minLum);

        // Melvor warm parchment palette (shadow -> midtone -> highlight)
        const float shR = 176f, shG = 161f, shB = 128f;
        const float midR = 219f, midG = 207f, midB = 178f;
        const float hiR = 237f, hiG = 227f, hiB = 201f;

        for (int i = 0; i < src.Length; i += 4)
        {
            byte sa = (byte)Math.Clamp((int)MathF.Round(src[i + 3] * dark.ModA), 0, 255);
            if (sa == 0)
                continue;

            float r = (src[i] / 255f) * dark.ModR;
            float g = (src[i + 1] / 255f) * dark.ModG;
            float b = (src[i + 2] / 255f) * dark.ModB;
            float lum = r * 0.299f + g * 0.587f + b * 0.114f;
            float t = Math.Clamp((lum - minLum) / span, 0f, 1f);

            float outR, outG, outB;
            if (t < 0.5f)
            {
                float u = t * 2f;
                outR = shR + (midR - shR) * u;
                outG = shG + (midG - shG) * u;
                outB = shB + (midB - shB) * u;
            }
            else
            {
                float u = (t - 0.5f) * 2f;
                outR = midR + (hiR - midR) * u;
                outG = midG + (hiG - midG) * u;
                outB = midB + (hiB - midB) * u;
            }

            dst[i] = (byte)Math.Clamp((int)MathF.Round(outR), 0, 255);
            dst[i + 1] = (byte)Math.Clamp((int)MathF.Round(outG), 0, 255);
            dst[i + 2] = (byte)Math.Clamp((int)MathF.Round(outB), 0, 255);
            dst[i + 3] = sa;
        }

        return new NineSliceSprite(
            dark.Width,
            dark.Height,
            dst,
            dark.MarginLeft,
            dark.MarginTop,
            dark.MarginRight,
            dark.MarginBottom,
            1f, 1f, 1f, 1f);
    }

    private static string FormatSprite(NineSliceSprite? s)
    {
        if (s == null)
            return "null";

        string path = string.IsNullOrEmpty(s.SourcePath) ? "<memory>" : s.SourcePath;
        return $"{path} ({s.Width}x{s.Height})";
    }

    private static NineSliceSprite? ExtractStyleBox(StyleBox? sb)
    {
        if (sb is not StyleBoxTexture sbt || sbt.Texture == null || !GodotObject.IsInstanceValid(sbt.Texture))
            return null;

        return ExtractTextureRegion(
            sbt.Texture,
            sbt.RegionRect,
            (int)Math.Round(sbt.TextureMarginLeft),
            (int)Math.Round(sbt.TextureMarginTop),
            (int)Math.Round(sbt.TextureMarginRight),
            (int)Math.Round(sbt.TextureMarginBottom),
            sbt.ModulateColor);
    }

    private static NineSliceSprite? ExtractTextureRegion(
        Texture2D texture,
        Rect2 region,
        int marginLeft,
        int marginTop,
        int marginRight,
        int marginBottom,
        Color mod)
    {
        try
        {
            using Image? fullImg = texture.GetImage();
            if (fullImg == null || fullImg.IsEmpty())
                return null;

            if (fullImg.IsCompressed())
            {
                if (fullImg.Decompress() != Error.Ok)
                    return null;
            }

            Image img = fullImg;
            Image? cropped = null;
            try
            {
                if (region.Size.X > 0 && region.Size.Y > 0)
                {
                    int rx = Math.Max(0, (int)region.Position.X);
                    int ry = Math.Max(0, (int)region.Position.Y);
                    int rw = Math.Min(fullImg.GetWidth() - rx, (int)region.Size.X);
                    int rh = Math.Min(fullImg.GetHeight() - ry, (int)region.Size.Y);

                    if (rw > 0 && rh > 0 &&
                        (rx != 0 || ry != 0 || rw != fullImg.GetWidth() || rh != fullImg.GetHeight()))
                    {
                        cropped = fullImg.GetRegion(new Rect2I(rx, ry, rw, rh));
                        img = cropped;
                    }
                }

                if (img.GetFormat() != Image.Format.Rgba8)
                    img.Convert(Image.Format.Rgba8);

                int w = img.GetWidth();
                int h = img.GetHeight();
                byte[] data = img.GetData();
                if (data == null || data.Length < w * h * 4)
                    return null;

                return new NineSliceSprite(
                    w,
                    h,
                    data,
                    Math.Clamp(marginLeft, 0, w / 2),
                    Math.Clamp(marginTop, 0, h / 2),
                    Math.Clamp(marginRight, 0, w / 2),
                    Math.Clamp(marginBottom, 0, h / 2),
                    mod.R,
                    mod.G,
                    mod.B,
                    mod.A,
                    texture.ResourcePath ?? string.Empty);
            }
            finally
            {
                cropped?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    private static PanelContainer? FindFirstPanelWithTexture(Node root)
    {
        foreach (Node child in root.GetChildren(includeInternal: true))
        {
            if (child is PanelContainer pc && pc.GetThemeStylebox("panel") is StyleBoxTexture)
                return pc;

            PanelContainer? nested = FindFirstPanelWithTexture(child);
            if (nested != null)
                return nested;
        }
        return null;
    }
}
