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
    private static bool IsBlank(Bitmap bitmap)
    {
        const int steps = 12;

        var anyInk = false;
        int minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0;

        for (var y = 1; y < steps; y++)
        {
            for (var x = 1; x < steps; x++)
            {
                var pixel = bitmap.GetPixel(
                    bitmap.Width * x / steps,
                    bitmap.Height * y / steps);

                if (pixel.A > 8 && (pixel.R > 8 || pixel.G > 8 || pixel.B > 8))
                    anyInk = true;

                minR = Math.Min(minR, pixel.R); maxR = Math.Max(maxR, pixel.R);
                minG = Math.Min(minG, pixel.G); maxG = Math.Max(maxG, pixel.G);
                minB = Math.Min(minB, pixel.B); maxB = Math.Max(maxB, pixel.B);
            }
        }

        if (!anyInk)
            return true;

        // A frame that is one flat colour edge to edge is the other way an app declines:
        // an Electron or Chromium window that has stopped painting (occluded for a while, tab
        // put to sleep) hands PrintWindow its white background and nothing else. Seen on
        // Obsidian windows in the mosaic, 2026-09-09. A real window has a title bar, a
        // toolbar, text: something that differs across a 12x12 sample. The cost is that a
        // genuinely empty white window gets no preview, which is no loss.
        var spread = Math.Max(maxR - minR, Math.Max(maxG - minG, maxB - minB));
        return spread < 12;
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
