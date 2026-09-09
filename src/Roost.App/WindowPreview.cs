using System.Drawing;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Roost.Interop;

// Both System.Drawing.Imaging and System.Windows.Media define PixelFormat. Capture happens
// in GDI+, so here it is always the GDI+ one.
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Roost.App;

/// <summary>
/// A still picture of a window, for telling three identically titled browser windows apart.
///
/// PrintWindow rather than a DWM thumbnail: DWM thumbnails cannot be composited into a
/// layered window, and the palette is layered because it has rounded corners and a shadow.
/// PrintWindow hands back a bitmap instead, which draws anywhere.
///
/// This is best-effort by design. Some apps decline to render, a minimised window has
/// nothing to render, and a window parked on another desktop may only have a stale frame to
/// give. Every one of those returns null and the palette simply shows no preview.
/// </summary>
public static class WindowPreview
{
    /// <summary>
    /// Captures <paramref name="hWnd"/>, scaled to fit <paramref name="maxWidth"/>. Returns
    /// a frozen bitmap safe to hand to the UI thread, or null if there was nothing to see.
    ///
    /// Call this off the UI thread. PrintWindow sends a synchronous message to the target
    /// application, so a wedged app blocks whoever asked.
    /// </summary>
    public static ImageSource? Capture(IntPtr hWnd, int maxWidth)
    {
        try
        {
            if (!Native.IsWindow(hWnd) || Native.IsIconic(hWnd))
                return null;

            if (!Native.GetWindowRect(hWnd, out var rect))
                return null;

            var width = rect.Width;
            var height = rect.Height;

            // Off-screen or degenerate. The upper bound guards against a bogus rect turning
            // into a multi-gigabyte allocation.
            if (width < 64 || height < 64 || width > 16_000 || height > 16_000)
                return null;

            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);

            using (var graphics = Graphics.FromImage(bitmap))
            {
                var hdc = graphics.GetHdc();

                try
                {
                    if (!Native.RenderWindow(hWnd, hdc))
                        return null;
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }
            }

            if (IsBlank(bitmap))
                return null;

            return ToImageSource(bitmap, maxWidth);
        }
        catch
        {
            // A preview is a nicety. Nothing here is worth surfacing to the user or
            // interrupting the search for.
            return null;
        }
    }

    /// <summary>
    /// An app that ignored PrintWindow usually still reports success and leaves the bitmap
    /// untouched, so "did anything get drawn" has to be answered by looking. Sampling a grid
    /// rather than every pixel keeps this cheap on a 4K window.
    /// </summary>
    private static bool IsBlank(Bitmap bitmap) => Spread(bitmap, 0.0) < 12;

    /// <summary>
    /// Whether the picture's body, below the title bar and toolbars, has anything in it. A
    /// Chromium window whose tab was put to sleep, or an Electron window that stopped
    /// painting while covered, draws its frame and a flat white page. That is a frame worth
    /// keeping only if nothing better comes; callers that can wait use this to decide to.
    /// </summary>
    public static bool HasBlankBody(ImageSource? image)
    {
        if (image is not BitmapSource source)
            return true;

        try
        {
            // Sample the lower 70% of the picture on a 12x12 grid straight from the pixels.
            var w = source.PixelWidth;
            var h = source.PixelHeight;
            var top = (int)(h * 0.3);
            var stride = w * 4;
            var pixels = new byte[stride * h];
            source.CopyPixels(pixels, stride, 0);

            int min = 255, max = 0;
            for (var y = 1; y < 12; y++)
            {
                for (var x = 1; x < 12; x++)
                {
                    var px = (top + (h - top) * y / 12) * stride + (w * x / 12) * 4;
                    for (var c = 0; c < 3; c++)
                    {
                        min = Math.Min(min, pixels[px + c]);
                        max = Math.Max(max, pixels[px + c]);
                    }
                }
            }

            return max - min < 12;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The colour range across a 12x12 sample of the bitmap, from <paramref name="fromFraction"/>
    /// of its height down. Zero means one flat colour: the picture of an app that has stopped
    /// painting (occluded Electron window, sleeping Chrome tab) is its white background and
    /// nothing else, handed back by PrintWindow with no error. Seen on Obsidian windows in
    /// the Comm mosaic, 2026-09-09. A real window has a title bar, a toolbar, text: something
    /// that differs across the grid. A genuinely empty white window gets no preview, no loss.
    /// </summary>
    private static int Spread(Bitmap bitmap, double fromFraction)
    {
        const int steps = 12;

        var top = (int)(bitmap.Height * fromFraction);
        var anyInk = false;
        int min = 255, max = 0;

        for (var y = 1; y < steps; y++)
        {
            for (var x = 1; x < steps; x++)
            {
                var pixel = bitmap.GetPixel(
                    bitmap.Width * x / steps,
                    top + (bitmap.Height - top) * y / steps);

                if (pixel.A > 8 && (pixel.R > 8 || pixel.G > 8 || pixel.B > 8))
                    anyInk = true;

                min = Math.Min(min, Math.Min(pixel.R, Math.Min(pixel.G, pixel.B)));
                max = Math.Max(max, Math.Max(pixel.R, Math.Max(pixel.G, pixel.B)));
            }
        }

        return anyInk ? max - min : 0;
    }

    private static ImageSource ToImageSource(Bitmap bitmap, int maxWidth)
    {
        // Scaling here rather than in the Image control keeps a 4K capture from sitting in
        // memory for the life of the palette, and there may be one of these per row visited.
        var scale = Math.Min(1.0, maxWidth / (double)bitmap.Width);

        var width = Math.Max(1, (int)(bitmap.Width * scale));
        var height = Math.Max(1, (int)(bitmap.Height * scale));

        using var scaled = new Bitmap(width, height, PixelFormat.Format32bppArgb);

        using (var graphics = Graphics.FromImage(scaled))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(bitmap, 0, 0, width, height);
        }

        var handle = scaled.GetHbitmap();

        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(
                handle, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

            source.Freeze();
            return source;
        }
        finally
        {
            // GetHbitmap allocates a GDI object that the caller owns. Leaking one per
            // preview would exhaust the desktop heap in a long-running tray app.
            DeleteObject(handle);
        }
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);
}
