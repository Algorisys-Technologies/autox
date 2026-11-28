using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;
using Rpa.Core.Selectors;
using Rpa.Core.Vision;
using Rpa.Drivers.Win32;

namespace Rpa.Drivers.Vision;

/// <summary>
/// Runs findImage: captures each matching window, looks for the reference image with <see cref="ImageMatcher"/>,
/// and optionally clicks its center. Reference images must be cut at the same display scale as the run
/// (both physical pixels): a capture taken at 150% will not match a screen at 100%.
/// </summary>
public sealed class ImageStepHandler : IStepHandler
{
    private readonly Dictionary<string, (DateTime Stamp, GrayImage Image)> _templates = new(StringComparer.OrdinalIgnoreCase);

    public bool CanHandle(FlowStep step) => step is FindImageStep;

    public async Task ExecuteAsync(FlowStep step, StepContext ctx, CancellationToken ct)
    {
        var s = (FindImageStep)step;
        var template = Template(ctx.Path(s.Image));
        var window = new WindowMatch
        {
            Title = s.Window.Title is null ? null : ctx.Text(s.Window.Title),
            Class = s.Window.Class is null ? null : ctx.Text(s.Window.Class),
            Process = s.Window.Process is null ? null : ctx.Text(s.Window.Process),
        };

        var deadline = DateTime.UtcNow + ctx.Timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var w in ctx.Engine.MatchWindows(window))
            {
                var bounds = Win32Window.Bounds(w.Handle);
                if (bounds.IsEmpty) continue;
                using var shot = VisionDriver.Capture(w.Handle, bounds);
                if (ImageMatcher.FindBest(ToGray(shot), template, s.Threshold) is not { } m) continue;

                var screen = new Rect(bounds.X + m.X, bounds.Y + m.Y, m.Width, m.Height);
                ctx.Log($"  image found at {screen} (score {m.Score:0.000})");
                if (s.Into is not null)
                    ctx.Variables[s.Into] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["x"] = (double)screen.X, ["y"] = (double)screen.Y, ["width"] = (double)screen.Width,
                        ["height"] = (double)screen.Height, ["score"] = Math.Round(m.Score, 4),
                    };
                if (s.Click)
                {
                    ctx.Desktop.Activate(w.Handle);
                    var button = s.Button.ToLowerInvariant() switch { "right" => MouseButton.Right, "middle" => MouseButton.Middle, _ => MouseButton.Left };
                    Input.Click(screen, button, s.Double);
                }
                return;
            }
            if (DateTime.UtcNow >= deadline)
            {
                if (!s.Required)
                {
                    if (s.Into is not null) ctx.Variables[s.Into] = null;
                    return;
                }
                throw new InvalidOperationException($"Image '{s.Image}' not found (threshold {s.Threshold}) within {ctx.Timeout.TotalSeconds:0.#}s.");
            }
            await Task.Delay(SelectorEngine.PollInterval * 2, ct);
        }
    }

    private GrayImage Template(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Reference image not found: {path}", path);
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_templates.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Image;
        using var bmp = new Bitmap(path);
        var img = ToGray(bmp);
        _templates[path] = (stamp, img);
        return img;
    }

    internal static GrayImage ToGray(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return GrayImage.FromBgra(bytes, bmp.Width, bmp.Height, data.Stride);
        }
        finally { bmp.UnlockBits(data); }
    }
}
