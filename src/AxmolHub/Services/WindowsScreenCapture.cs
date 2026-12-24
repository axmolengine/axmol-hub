using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using AxmolHub.Core;
using static AxmolHub.WindowsNativeInterop;

namespace AxmolHub;

/// <summary>
/// The Windows capture host: GDI draws a window (or the whole display) into a memory bitmap, the pixels come back
/// through <c>GetDIBits</c>, and Avalonia encodes the PNG that Hub stores beside the session.
///
/// This is the repository's first <c>DllImport</c>, and the choice of API is the one Windows documents for this
/// job: <c>PrintWindow</c> with <c>PW_RENDERFULLCONTENT</c> (then plain <c>PrintWindow</c>) asks a window to draw
/// itself off-screen; when that fails or comes back blank, an unoccluded desktop crop of the window's visible DWM
/// frame recovers visible pixels without capturing covering windows. <c>Windows.Graphics.Capture</c> was rejected on
/// purpose — it needs a <c>-windows</c> target framework or CsWinRT, which would break the three-platform build
/// this project keeps, and on Windows 11 it puts a yellow permission border around every capture.
///
/// Every failure answers <c>null</c> rather than throwing: the tool's contract is a sentence the model can act
/// on, and a stack trace from the host is not one. The blank-frame rule that decides whether a frame is worth
/// sending at all lives in <see cref="WorkspaceTools"/> on top of <see cref="FrameAnalysis"/>, not here.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsScreenCapture
{
    /// <summary>Ask the window to draw its non-client area too. Without this flag a window that composes its own
    /// content hands back the frame and nothing inside it.</summary>
    private const uint RenderFullContent = 0x0002;

    private const uint CopyPixel = 0x00CC0020; // SRCCOPY: the bits as they are.
    private const uint GaRoot = 2;
    private const int VirtualLeft = 76;
    private const int VirtualTop = 77;
    private const int VirtualWidth = 78;
    private const int VirtualHeight = 79;
    private const int DibRgbColors = 0;

    private readonly record struct PixelBuffer(byte[] Pixels, int Width, int Height, FrameStats Stats);

    /// <summary>The bridge <see cref="WorkspaceToolScope"/> hands to the capture tool.</summary>
    public static ScreenCaptureBridge Bridge() => new(List, Grab);

    /// <summary>Top-level windows a person could point at: visible, uncloaked, titled, and big enough to be worth
    /// looking at. Message-only and tooltip windows are excluded by that size floor rather than by a style mask,
    /// because the styles disagree across toolkit owners and a 1×1 window is never the answer either way.</summary>
    public static IReadOnlyList<CapturableWindow> List()
    {
        var found = new List<CapturableWindow>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || IsIconic(handle) || IsWindowCloaked(handle)
                || GetWindowTextLength(handle) == 0) return true;
            var title = new StringBuilder(GetWindowTextLength(handle) + 1);
            if (GetWindowText(handle, title, title.Capacity) == 0) return true;
            if (!TryGetVisibleWindowRect(handle, out var rect)) return true;
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width < 32 || height < 32) return true;
            GetWindowThreadProcessId(handle, out var processId);
            found.Add(new CapturableWindow(handle, title.ToString(), processId, width, height)
                { Owner = DesktopApplicationIdentity.Resolve(processId), Left = rect.Left, Top = rect.Top });
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Draw <paramref name="window"/>, or the whole virtual display when it is <c>null</c>, and return
    /// the PNG plus the statistics read off the pixels themselves.</summary>
    public static CapturedFrame? Grab(CapturableWindow? window)
    {
        // Printing a window that belongs to *this* process makes Windows send it a paint message, which our own
        // window would handle on the UI thread from a background thread. The Avalonia rule in this project is
        // that anything touching the visual tree is marshalled, so a self-capture hops and everything else —
        // another application's window — is drawn from wherever the tool loop happens to be.
        if (window is { } target && Owns(target.Handle) && !Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.Invoke(() => GrabCore(target));
        return GrabCore(window);
    }

    private static bool Owns(nint handle)
    {
        GetWindowThreadProcessId(handle, out var processId);
        return processId == Environment.ProcessId;
    }

    private static CapturedFrame? GrabCore(CapturableWindow? window)
    {
        if (window is null)
        {
            var full = GrabDesktopPixels(GetSystemMetrics(VirtualLeft), GetSystemMetrics(VirtualTop),
                GetSystemMetrics(VirtualWidth), GetSystemMetrics(VirtualHeight));
            return full is { } screen ? EncodeFrame(screen) : null;
        }

        if (ComputerUseTarget.FromWindow(window) is not { } approved || !approved.Find(List()).Ok) return null;
        if (!MatchesObservedGeometry(window, out var visible)) return null;

        var printed = TryPrintWindow(window.Handle, visible);
        if (printed is { } ok && !ok.Stats.IsBlank()) return EncodeFrame(ok);

        // Fall back to visible desktop pixels only when the target is visibly exposed on screen.
        // If Hub or the same authorized app owns foreground, hand focus to the target first.
        var exposed = IsVisibleForDesktopCrop(window.Handle, window.ProcessId, visible)
            || TryBringToFrontForCapture(window, approved, out visible);
        if (!exposed) return printed is { } blank ? EncodeFrame(blank) : null;

        var desktop = GrabDesktopPixels(visible.Left, visible.Top,
            visible.Right - visible.Left, visible.Bottom - visible.Top);
        return desktop is { } recovered ? EncodeFrame(recovered)
            : printed is { } fallback ? EncodeFrame(fallback) : null;
    }

    private static PixelBuffer? TryPrintWindow(nint handle, NativeRect visible)
    {
        if (!GetWindowRect(handle, out var outer)) return null;
        var outerWidth = outer.Right - outer.Left;
        var outerHeight = outer.Bottom - outer.Top;
        var cropX = visible.Left - outer.Left;
        var cropY = visible.Top - outer.Top;
        var width = visible.Right - visible.Left;
        var height = visible.Bottom - visible.Top;
        if (outerWidth < 1 || outerHeight < 1 || width < 1 || height < 1
            || cropX < 0 || cropY < 0 || cropX + width > outerWidth || cropY + height > outerHeight)
            return null;

        var full = CapturePixels(handle, outerWidth, outerHeight, cropX, cropY, width, height,
            (memory, _) => PrintWindow(handle, memory, RenderFullContent));
        if (full is { } ok && !ok.Stats.IsBlank()) return ok;

        var plain = CapturePixels(handle, outerWidth, outerHeight, cropX, cropY, width, height,
            (memory, _) => PrintWindow(handle, memory, 0));
        return plain is { } plainOk && !plainOk.Stats.IsBlank() ? plainOk : full ?? plain;
    }

    private static PixelBuffer? GrabDesktopPixels(int left, int top, int width, int height)
        => CapturePixels(nint.Zero, width, height, 0, 0, width, height,
            (memory, source) => BitBlt(memory, 0, 0, width, height, source, left, top, CopyPixel));

    private static PixelBuffer? CapturePixels(nint dcOwner, int bitmapWidth, int bitmapHeight,
        int cropX, int cropY, int width, int height, Func<nint, nint, bool> draw)
    {
        if (bitmapWidth < 1 || bitmapHeight < 1 || width < 1 || height < 1) return null;
        var source = dcOwner == nint.Zero ? GetDC(nint.Zero) : GetWindowDC(dcOwner);
        if (source == nint.Zero) return null;
        var memory = CreateCompatibleDC(source);
        var bitmap = nint.Zero;
        var previous = nint.Zero;
        try
        {
            if (memory == nint.Zero) return null;
            bitmap = CreateCompatibleBitmap(source, bitmapWidth, bitmapHeight);
            if (bitmap == nint.Zero) return null;
            previous = SelectObject(memory, bitmap);
            if (!draw(memory, source)) return null;
            // GetDIBits documents that the bitmap must not remain selected into a device context.
            SelectObject(memory, previous);
            previous = nint.Zero;
            return ReadNormalized(source, bitmap, bitmapWidth, bitmapHeight, cropX, cropY, width, height);
        }
        catch (ExternalException) { return null; }
        finally
        {
            if (previous != nint.Zero) SelectObject(memory, previous);
            if (bitmap != nint.Zero) DeleteObject(bitmap);
            if (memory != nint.Zero) DeleteDC(memory);
            ReleaseDC(dcOwner, source);
        }
    }

    private static bool TryBringToFrontForCapture(CapturableWindow window, ComputerUseTarget approved,
        out NativeRect settled)
    {
        settled = default;
        if (Owns(window.Handle)) return false;
        var foreground = GetForegroundWindow();
        if (foreground == nint.Zero || foreground == window.Handle) return false;
        if (GetWindowThreadProcessId(foreground, out var fgPid) == 0 || fgPid <= 0) return false;
        var canHandoff = fgPid == Environment.ProcessId || fgPid == approved.ProcessId
            || (DesktopApplicationIdentity.Resolve(fgPid) is { } owner
                && approved.Application.IsSameApplication(owner.Application));
        if (!canHandoff || !SetForegroundWindow(window.Handle)) return false;

        var deadline = Environment.TickCount64 + 400;
        while (true)
        {
            if (!MatchesObservedGeometry(window, out var current)) return false;
            if (GetForegroundWindow() == window.Handle
                && IsVisibleForDesktopCrop(window.Handle, window.ProcessId, current))
            {
                // Give DWM a brief frame interval to compose the raised window before reading desktop pixels.
                Thread.Sleep(50);
                return MatchesObservedGeometry(window, out settled)
                       && IsVisibleForDesktopCrop(window.Handle, window.ProcessId, settled);
            }
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(25);
        }
    }

    /// <summary>Checks whether the window is visibly exposed via Windows' own hit-test at the center and four
    /// inset quadrant points, avoiding false positives from taskbar edges or click-through overlays.</summary>
    private static bool IsVisibleForDesktopCrop(nint handle, int processId, NativeRect rect)
    {
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width < 1 || height < 1) return false;

        bool Hits(int x, int y)
        {
            var hit = WindowFromPoint(new NativePoint(x, y));
            if (hit == nint.Zero) return false;
            GetWindowThreadProcessId(hit, out var pid);
            return pid == processId || GetAncestor(hit, GaRoot) == handle;
        }

        if (!Hits(rect.Left + width / 2, rect.Top + height / 2)) return false;
        var dx = Math.Max(1, width * 15 / 100);
        var dy = Math.Max(1, height * 15 / 100);
        var cornerHits = (Hits(rect.Left + dx, rect.Top + dy) ? 1 : 0)
            + (Hits(rect.Right - 1 - dx, rect.Top + dy) ? 1 : 0)
            + (Hits(rect.Left + dx, rect.Bottom - 1 - dy) ? 1 : 0)
            + (Hits(rect.Right - 1 - dx, rect.Bottom - 1 - dy) ? 1 : 0);
        return cornerHits >= 3;
    }

    private static bool MatchesObservedGeometry(CapturableWindow window, out NativeRect rect)
        => TryGetVisibleWindowRect(window.Handle, out rect)
           && rect.Left == window.Left && rect.Top == window.Top
           && rect.Right - rect.Left == window.Width && rect.Bottom - rect.Top == window.Height
           && !IsIconic(window.Handle) && !IsWindowCloaked(window.Handle);

    private static PixelBuffer? ReadNormalized(nint source, nint bitmap, int bitmapWidth, int bitmapHeight,
        int cropX, int cropY, int width, int height)
    {
        var info = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = bitmapWidth,
            // Negative height asks for a top-down DIB, matching the row order of FrameAnalysis and Avalonia.
            Height = -bitmapHeight,
            Planes = 1,
            BitCount = 32,
            Compression = 0, // BI_RGB
        };
        var raw = new byte[bitmapWidth * bitmapHeight * 4];
        if (GetDIBits(source, bitmap, 0, (uint)bitmapHeight, raw, ref info, DibRgbColors) == 0) return null;
        byte[] pixels;
        if (cropX == 0 && cropY == 0 && width == bitmapWidth && height == bitmapHeight)
        {
            pixels = raw;
        }
        else
        {
            pixels = new byte[width * height * 4];
            var rowBytes = width * 4;
            var srcStride = bitmapWidth * 4;
            for (var row = 0; row < height; row++)
                Buffer.BlockCopy(raw, (cropY + row) * srcStride + cropX * 4, pixels, row * rowBytes, rowBytes);
        }
        // GDI leaves the alpha byte at zero; opaque windows must become opaque before analysis and encoding.
        for (var offset = 3; offset < pixels.Length; offset += 4) pixels[offset] = 0xFF;
        var stats = FrameAnalysis.Analyze(pixels, width, height, width * 4);
        return new PixelBuffer(pixels, width, height, stats);
    }

    private static CapturedFrame EncodeFrame(PixelBuffer buffer)
        => new(Encode(buffer.Pixels, buffer.Width, buffer.Height), buffer.Width, buffer.Height, buffer.Stats)
            { ContentFingerprint = FrameAnalysis.Fingerprint(buffer.Pixels) };

    private static byte[] Encode(byte[] pixels, int width, int height)
    {
        using var staged = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var framebuffer = staged.Lock())
        {
            var bytes = Math.Min(pixels.Length, framebuffer.RowBytes * height);
            Marshal.Copy(pixels, 0, framebuffer.Address, bytes);
        }
        using var stream = new MemoryStream();
        staged.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    private delegate bool EnumWindowsProc(nint handle, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder buffer, int length);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(nint handle, nint deviceContext, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetWindowDC(nint handle);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint handle);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint handle, nint deviceContext);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint deviceContext, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source,
        int sourceX, int sourceY, uint rasterOperation);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint deviceContext, nint bitmap, uint startScan, uint scanLines,
        [In, Out] byte[] bits, ref BitmapInfoHeader information, uint usage);
}
