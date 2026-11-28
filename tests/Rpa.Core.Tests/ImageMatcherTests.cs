using Rpa.Core.Vision;

namespace Rpa.Core.Tests;

public class ImageMatcherTests
{
    private static GrayImage Noise(int w, int h, int seed)
    {
        var r = new Random(seed);
        var img = new GrayImage(w, h);
        for (var i = 0; i < img.Pixels.Length; i++) img.Pixels[i] = r.Next(256);
        return img;
    }

    /// <summary>A button-like patch: border, fill and a few "letters".</summary>
    private static GrayImage Button(int w, int h)
    {
        var b = new GrayImage(w, h);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var border = x < 2 || y < 2 || x >= w - 2 || y >= h - 2;
            var glyph = y > h / 3 && y < 2 * h / 3 && (x / 5) % 2 == 0 && x > 8 && x < w - 8;
            b[x, y] = border ? 40 : glyph ? 20 : 220;
        }
        return b;
    }

    private static GrayImage Embed(GrayImage bg, GrayImage patch, int px, int py, float gain = 1, float bias = 0)
    {
        var o = new GrayImage(bg.Width, bg.Height, (float[])bg.Pixels.Clone());
        for (var y = 0; y < patch.Height; y++)
        for (var x = 0; x < patch.Width; x++)
            o[px + x, py + y] = Math.Clamp(patch[x, y] * gain + bias, 0, 255);
        return o;
    }

    [Fact]
    public void Finds_exact_position_with_coarse_to_fine_search()
    {
        var tpl = Button(80, 28);
        var screen = Embed(Noise(640, 400, 1), tpl, 333, 217);
        var m = ImageMatcher.FindBest(screen, tpl);
        Assert.NotNull(m);
        Assert.Equal((333, 217), (m.Value.X, m.Value.Y));
        Assert.True(m.Value.Score > 0.99);
    }

    [Fact]
    public void Tolerates_brightness_and_contrast_changes()
    {
        var tpl = Button(60, 24);
        var screen = Embed(Noise(300, 200, 2), tpl, 17, 150, gain: 0.7f, bias: 40);
        var m = ImageMatcher.FindBest(screen, tpl);
        Assert.Equal((17, 150), (m?.X, m?.Y));
    }

    [Fact]
    public void Small_templates_use_a_full_search()
    {
        var tpl = Button(14, 10);
        var screen = Embed(Noise(120, 90, 3), tpl, 99, 3);
        Assert.Equal((99, 3), (ImageMatcher.FindBest(screen, tpl)?.X, ImageMatcher.FindBest(screen, tpl)?.Y));
    }

    [Fact]
    public void Missing_template_is_below_threshold()
    {
        Assert.Null(ImageMatcher.FindBest(Noise(400, 300, 4), Button(80, 28), threshold: 0.8));
        Assert.Null(ImageMatcher.FindBest(Noise(40, 30, 5), Button(80, 28)));   // template larger than image
    }

    [Fact]
    public void Gray_from_bgra_uses_stride()
    {
        // 2x1 image with 12-byte stride (4 bytes padding): blue then red pixel.
        var bytes = new byte[] { 255, 0, 0, 255, 0, 0, 255, 255, 9, 9, 9, 9 };
        var g = GrayImage.FromBgra(bytes, 2, 1, 12);
        Assert.Equal(0.114f * 255, g[0, 0], 3);
        Assert.Equal(0.299f * 255, g[1, 0], 3);
    }
}
