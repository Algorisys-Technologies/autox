using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Rpa.Core.Drivers;
using Rpa.Core.Text;
using Rpa.Drivers.Win32;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;
using Rect = Rpa.Core.Drivers.Rect;

namespace Rpa.Drivers.Vision;

/// <summary>
/// Reads text from pixels with the OCR engine built into Windows 10+ (Windows.Media.Ocr, using the
/// user's installed OCR languages). It is the fallback for text that no other driver sees: DirectWrite or
/// GDI+ text, Citrix/RDP sessions, canvases, images.
/// The root element is the window; its children are text lines in reading order. Actions are real input.
/// Slower than the other drivers (a capture and an OCR pass per lookup), so it runs last.
/// </summary>
public sealed partial class VisionDriver : IAutomationDriver
{
    /// <summary>Small UI fonts OCR much better when enlarged.</summary>
    public static int Upscale { get; set; } = 2;

    private readonly OcrEngine? _engine = OcrEngine.TryCreateFromUserProfileLanguages();

    public string Name => "vision";
    public int Priority => 50;

    public bool Available => _engine is not null;

    public DriverFit Probe(nint windowHandle) =>
        _engine is not null && Win32Window.Exists(windowHandle) && !Win32Window.Bounds(windowHandle).IsEmpty ? DriverFit.Partial : DriverFit.None;

    public IUiElement? GetRoot(nint windowHandle) =>
        _engine is null || !Win32Window.Exists(windowHandle) ? null : new VisionWindowElement(windowHandle, this);

    /// <summary>OCR words of the window as runs in screen coordinates (one run per word).</summary>
    internal IReadOnlyList<TextRun> Read(nint hwnd)
    {
        var bounds = Win32Window.Bounds(hwnd);
        if (bounds.IsEmpty || _engine is null) return [];
        using var shot = Capture(hwnd, bounds);
        var scale = Math.Max(1, Upscale);
        if (Math.Max(bounds.Width, bounds.Height) * scale > OcrEngine.MaxImageDimension) scale = 1;
        using var img = scale == 1 ? shot : new Bitmap(shot, bounds.Width * scale, bounds.Height * scale);

        var result = _engine.RecognizeAsync(ToSoftwareBitmap(img)).AsTask().GetAwaiter().GetResult();
        var runs = new List<TextRun>();
        foreach (var line in result.Lines)
        foreach (var word in line.Words)
        {
            var r = word.BoundingRect;
            runs.Add(new TextRun(hwnd, new Rect(
                bounds.X + (int)(r.X / scale), bounds.Y + (int)(r.Y / scale),
                Math.Max(1, (int)Math.Ceiling(r.Width / scale)), Math.Max(1, (int)Math.Ceiling(r.Height / scale))), word.Text));
        }
        return runs;
    }

    /// <summary>PrintWindow works when the window is partly covered; if it yields a blank image, copy the screen instead.</summary>
    internal static Bitmap Capture(nint hwnd, Rect bounds)
    {
        var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            var hdc = g.GetHdc();
            bool ok;
            try { ok = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT); }
            finally { g.ReleaseHdc(hdc); }
            if (!ok || IsBlank(bmp))
                g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, new Size(bounds.Width, bounds.Height));
        }
        return bmp;
    }

    /// <summary>Saves a PNG of part of a window: client coordinates in physical pixels (what findImage matches against).</summary>
    public static void Snip(nint hwnd, int clientX, int clientY, int width, int height, string path)
    {
        var bounds = Win32Window.Bounds(hwnd);
        var (ox, oy) = Win32Window.ClientOrigin(hwnd);
        using var shot = Capture(hwnd, bounds);
        var x = ox - bounds.X + clientX;
        var y = oy - bounds.Y + clientY;
        if (x < 0 || y < 0 || x + width > shot.Width || y + height > shot.Height || width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "The region is outside the window.");
        using var part = shot.Clone(new System.Drawing.Rectangle(x, y, width, height), shot.PixelFormat);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        part.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static bool IsBlank(Bitmap bmp)
    {
        var first = bmp.GetPixel(0, 0);
        for (var y = 0; y < bmp.Height; y += Math.Max(1, bmp.Height / 16))
        for (var x = 0; x < bmp.Width; x += Math.Max(1, bmp.Width / 16))
            if (bmp.GetPixel(x, y) != first) return false;
        return true;
    }

    private static SoftwareBitmap ToSoftwareBitmap(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            var buffer = CryptographicBuffer.CreateFromByteArray(bytes);
            // GDI+ 32bppArgb is BGRA in memory.
            return SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8, bmp.Width, bmp.Height, BitmapAlphaMode.Premultiplied);
        }
        finally { bmp.UnlockBits(data); }
    }

    private const uint PW_RENDERFULLCONTENT = 2;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PrintWindow(nint hwnd, nint hdc, uint flags);
}

internal sealed class VisionWindowElement(nint hwnd, VisionDriver driver) : IUiElement
{
    private List<VisionTextElement>? _lines;
    private ElementInfo? _info;

    public string Driver => "vision";

    public ElementInfo Info => _info ??= new ElementInfo
    {
        Role = "window",
        Name = Win32Window.Text(hwnd),
        ClassName = Win32Window.ClassName(hwnd),
        Bounds = Win32Window.Bounds(hwnd),
        WindowHandle = hwnd,
        ProcessId = Win32Window.ProcessId(hwnd),
    };

    public IEnumerable<IUiElement> Children() => _lines ??= TextRunMerger.MergeLines(driver.Read(hwnd))
        .Where(l => l.Text.Trim().Length > 0)
        .Select(l => new VisionTextElement(l, Info.ProcessId))
        .ToList();

    public string? GetText() => string.Join("\n", Children().Select(c => c.Info.Text));
    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false) => Input.Click(Info.Bounds, button, doubleClick);
    public void SetText(string text) => throw new ActionNotSupportedException(Driver, "setText on a window");
    public void Focus() => Input.Click(Info.Bounds);
}

/// <summary>A line of recognized text. OCR can misread characters: prefer patterns (wildcards, re:) in selectors.</summary>
internal sealed class VisionTextElement(TextRun line, int pid) : IUiElement
{
    public string Driver => "vision";

    public ElementInfo Info { get; } = new()
    {
        Role = "text",
        Name = line.Text.Trim(),
        Text = line.Text.Trim(),
        Bounds = line.Bounds,
        WindowHandle = line.Window,
        ProcessId = pid,
    };

    public IEnumerable<IUiElement> Children() => [];
    public string? GetText() => Info.Text;
    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false) => Input.Click(Info.Bounds, button, doubleClick);
    public void Focus() => Input.Click(Info.Bounds);

    public void SetText(string value)
    {
        Focus();
        Input.SelectAllAndDelete();
        Input.Type(value);
    }
}
