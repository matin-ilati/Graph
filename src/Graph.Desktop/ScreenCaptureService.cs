using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Graph.Desktop;

/// <summary>
/// Ultra-lightweight, zero-dependency Windows screen capturer using GDI BitBlt + WPF JPEG encoder.
/// Skips identical frames via SHA-256 diffing so static screens consume 0 kbps.
/// </summary>
public sealed class ScreenCaptureService : IDisposable
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int Srccopy = 0x00CC0020;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
        IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    private CancellationTokenSource? _cts;
    private byte[]? _lastHash;

    public bool IsSharing { get; private set; }
    public int Fps { get; set; } = 5;
    public int Quality { get; set; } = 55;
    public int MaxWidth { get; set; } = 1024;

    public event Func<int, int, byte[], Task>? FrameCaptured;

    public void Start()
    {
        if (IsSharing)
            return;

        IsSharing = true;
        _lastHash = null;
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => CaptureLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        IsSharing = false;
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _lastHash = null;
    }

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsSharing)
        {
            var started = DateTimeOffset.UtcNow;
            try
            {
                var frame = CaptureScaledJpeg(MaxWidth, Quality);
                if (frame is not null)
                {
                    var hash = SHA256.HashData(frame.Value.JpegBytes);
                    if (_lastHash is null || !hash.AsSpan().SequenceEqual(_lastHash))
                    {
                        _lastHash = hash;
                        if (FrameCaptured is not null)
                            await FrameCaptured(frame.Value.Width, frame.Value.Height, frame.Value.JpegBytes);
                    }
                }
            }
            catch
            {
            }

            var targetDelayMs = Math.Clamp(1000 / Math.Clamp(Fps, 1, 15), 66, 1000);
            var elapsed = (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
            var remaining = targetDelayMs - elapsed;
            if (remaining > 5)
            {
                try { await Task.Delay(remaining, ct); } catch { break; }
            }
        }
    }

    public static (int Width, int Height, byte[] JpegBytes)? CaptureScaledJpeg(int maxWidth, int quality)
    {
        var screenW = GetSystemMetrics(SmCxScreen);
        var screenH = GetSystemMetrics(SmCyScreen);
        if (screenW <= 0 || screenH <= 0)
            return null;

        var desktopDc = GetDC(IntPtr.Zero);
        if (desktopDc == IntPtr.Zero)
            return null;

        var memDc = IntPtr.Zero;
        var hBitmap = IntPtr.Zero;
        var oldObj = IntPtr.Zero;

        try
        {
            memDc = CreateCompatibleDC(desktopDc);
            hBitmap = CreateCompatibleBitmap(desktopDc, screenW, screenH);
            oldObj = SelectObject(memDc, hBitmap);

            if (!BitBlt(memDc, 0, 0, screenW, screenH, desktopDc, 0, 0, Srccopy))
                return null;

            BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());

            var outW = screenW;
            var outH = screenH;
            if (screenW > maxWidth)
            {
                var scale = maxWidth / (double)screenW;
                outW = maxWidth;
                outH = Math.Max(1, (int)Math.Round(screenH * scale));
                src = new TransformedBitmap(src, new ScaleTransform(scale, scale));
            }

            src.Freeze();
            var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 25, 90) };
            encoder.Frames.Add(BitmapFrame.Create(src));

            using var ms = new MemoryStream();
            encoder.Save(ms);
            return (outW, outH, ms.ToArray());
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero)
                DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, desktopDc);
        }
    }

    public void Dispose() => Stop();
}
