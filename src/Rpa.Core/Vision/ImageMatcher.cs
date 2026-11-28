namespace Rpa.Core.Vision;

/// <summary>Grayscale image, row-major, values 0..255.</summary>
public sealed class GrayImage
{
    public GrayImage(int width, int height, float[]? pixels = null)
    {
        if (width <= 0 || height <= 0) throw new ArgumentException("Image must not be empty.");
        Width = width;
        Height = height;
        Pixels = pixels ?? new float[width * height];
        if (Pixels.Length != width * height) throw new ArgumentException("Pixel count does not match the size.");
    }

    public int Width { get; }
    public int Height { get; }
    public float[] Pixels { get; }

    public float this[int x, int y]
    {
        get => Pixels[y * Width + x];
        set => Pixels[y * Width + x] = value;
    }

    /// <summary>From 32-bit BGRA bytes (stride = bytes per row), using luma weights.</summary>
    public static GrayImage FromBgra(byte[] bgra, int width, int height, int stride)
    {
        var img = new GrayImage(width, height);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = y * stride + x * 4;
            img.Pixels[y * width + x] = 0.114f * bgra[i] + 0.587f * bgra[i + 1] + 0.299f * bgra[i + 2];
        }
        return img;
    }

    /// <summary>Box-filter downscale by an integer factor.</summary>
    public GrayImage Downscale(int factor)
    {
        if (factor <= 1) return this;
        int w = Math.Max(1, Width / factor), h = Math.Max(1, Height / factor);
        var o = new GrayImage(w, h);
        var n = factor * factor;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            float sum = 0;
            for (var dy = 0; dy < factor; dy++)
            for (var dx = 0; dx < factor; dx++)
                sum += this[x * factor + dx, y * factor + dy];
            o[x, y] = sum / n;
        }
        return o;
    }
}

public readonly record struct ImageMatch(int X, int Y, int Width, int Height, double Score);

/// <summary>
/// Finds a template inside an image with zero-mean normalized cross-correlation (score -1..1, 1 = identical up to
/// brightness and contrast). Coarse-to-fine: a full search on downscaled copies, then a local refinement at full
/// size around the best coarse candidates.
/// </summary>
public static class ImageMatcher
{
    /// <summary>Smallest template side kept when downscaling; smaller loses too much detail.</summary>
    private const int MinCoarseSide = 12;
    private const int Candidates = 5;

    public static ImageMatch? FindBest(GrayImage image, GrayImage template, double threshold = 0.9)
    {
        if (template.Width > image.Width || template.Height > image.Height) return null;

        var factor = 1;
        while (Math.Min(template.Width, template.Height) / (factor * 2) >= MinCoarseSide) factor *= 2;

        IEnumerable<(int X, int Y)> starts;
        int radius;
        if (factor == 1)
        {
            starts = [(-1, -1)];   // full search
            radius = 0;
        }
        else
        {
            var img = image.Downscale(factor);
            var tpl = template.Downscale(factor);
            starts = Search(img, tpl, 0, 0, img.Width - tpl.Width, img.Height - tpl.Height)
                .OrderByDescending(c => c.Score).Take(Candidates)
                .Select(c => (c.X * factor, c.Y * factor)).ToList();
            radius = factor * 2;
        }

        ImageMatch? best = null;
        foreach (var (sx, sy) in starts)
        {
            var (x0, y0, x1, y1) = sx < 0
                ? (0, 0, image.Width - template.Width, image.Height - template.Height)
                : (Math.Max(0, sx - radius), Math.Max(0, sy - radius),
                   Math.Min(image.Width - template.Width, sx + radius), Math.Min(image.Height - template.Height, sy + radius));
            foreach (var c in Search(image, template, x0, y0, x1, y1))
                if (best is null || c.Score > best.Value.Score) best = c;
        }
        return best is { } b && b.Score >= threshold ? b : null;
    }

    /// <summary>Best match per position in the rectangle of top-left positions [x0..x1] x [y0..y1], as a short list of local maxima.</summary>
    private static IEnumerable<ImageMatch> Search(GrayImage img, GrayImage tpl, int x0, int y0, int x1, int y1)
    {
        int tw = tpl.Width, th = tpl.Height, n = tw * th;
        double tMean = tpl.Pixels.Average();
        var tz = new float[n];
        double tVar = 0;
        for (var i = 0; i < n; i++) { tz[i] = (float)(tpl.Pixels[i] - tMean); tVar += tz[i] * tz[i]; }
        var flatTemplate = tVar < 1e-6;

        var results = new List<ImageMatch>();
        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
        {
            double sum = 0, sumSq = 0, cross = 0;
            for (var ty = 0; ty < th; ty++)
            {
                var row = (y + ty) * img.Width + x;
                var trow = ty * tw;
                for (var tx = 0; tx < tw; tx++)
                {
                    double v = img.Pixels[row + tx];
                    sum += v;
                    sumSq += v * v;
                    cross += v * tz[trow + tx];
                }
            }
            var iVar = sumSq - sum * sum / n;
            double score;
            if (flatTemplate) score = iVar < 1e-6 && Math.Abs(sum / n - tMean) < 8 ? 1 : 0;   // plain color patch
            else if (iVar < 1e-6) score = 0;
            else score = cross / Math.Sqrt(iVar * tVar);
            results.Add(new ImageMatch(x, y, tw, th, score));
        }
        return results;
    }
}
