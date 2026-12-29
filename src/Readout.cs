// Finding a game's own FPS and latency readout on the screen, so the overlay can line up with it (see
// Overlay). Halo Infinite's, for one, sits in the top-right corner in a match, and lower and further in
// on its menus. Every few seconds, one picture of the game's window (Windows Graphics Capture, the way
// OBS takes one; the overlay is another window, so it's never in it), only its top corners copied off the
// GPU, read with Windows' own text recognition on this PC. Nothing is kept or sent, and the game's memory
// and files are never touched.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation.Metadata;
using Windows.Globalization;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using WinRT;

namespace VramMeter;

// A readout's place, in pixels.
public readonly record struct Box(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public int MiddleX => (Left + Right) / 2;
    public int MiddleY => (Top + Bottom) / 2;
    public Box Union(Box o) => new(Math.Min(Left, o.Left), Math.Min(Top, o.Top), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));
    public Box Offset(int x, int y) => new(Left + x, Top + y, Right + x, Bottom + y);
}

// One look at the game: Read is false when there was no picture to look at, which says nothing either way.
public readonly record struct Look(bool Read, Box? At);

public sealed class Readout : IDisposable
{
    // Capturing one window without a yellow border around it takes Windows 11 (or Server 2022).
    public static bool Supported { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)
        && GraphicsCaptureSession.IsSupported()
        && ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired")
        && Engine != null;

    static OcrEngine? engine;
    static OcrEngine? Engine => engine ??= OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.TryCreateFromLanguage(new Language("en-US"));

    // How much of the window's width and height each top corner covers.
    const double CornerWidth = 0.35, CornerHeight = 0.08;

    // The readout in the window's top corners, in screen pixels. `luid`: the GPU of the display it's on.
    public async Task<Look> Find(IntPtr hwnd, long luid)
    {
        if (!Client(hwnd, out var client, out var frame)) return default;
        int w = (int)(client.Width * CornerWidth), h = (int)(client.Height * CornerHeight);
        if (w < 100 || h < 20) return default;
        var right = new Box(client.Right - w, client.Top, client.Right, client.Top + h);
        var left = new Box(client.Left, client.Top, client.Left + w, client.Top + h);
        var pictures = await Capture(hwnd, luid, new[] { right.Offset(-frame.Left, -frame.Top), left.Offset(-frame.Left, -frame.Top) }).ConfigureAwait(false);
        if (pictures == null) return default;
        foreach (var (corner, pixels) in new[] { right, left }.Zip(pictures))
            if (await Read(pixels, w, h, client.Height).ConfigureAwait(false) is Box b)
                return new(true, b.Offset(corner.Left, corner.Top));
        return new(true, null);
    }

    // The readout in a picture (BGRA) of part of a window `windowHeight` tall, or null.
    public static async Task<Box?> Read(byte[] bgra, int w, int h, int windowHeight)
    {
        // Small text reads better enlarged.
        int scale = windowHeight >= 1800 ? 1 : 2;
        // As it is; then the near-white text alone, for a bright or busy scene behind it. All three unless one
        // sees both an FPS and a latency: a busy scene can hide one of them from one.
        Box? all = null;
        foreach (int above in new[] { 0, 225, 170 })
        {
            var picture = Prepare(bgra, w, h, scale, above);
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(picture.AsBuffer(), BitmapPixelFormat.Bgra8, w * scale, h * scale, BitmapAlphaMode.Ignore);
            var result = await Engine!.RecognizeAsync(bitmap).AsTask().ConfigureAwait(false);
            // A guessed tilt of the text turns its boxes about the picture's middle: turn them back.
            double tilt = (result.TextAngle ?? 0) * Math.PI / 180, sin = Math.Sin(tilt), cos = Math.Cos(tilt);
            Box Upright(Windows.Foundation.Rect r)
            {
                double mx = w * scale / 2.0, my = h * scale / 2.0, dx = r.X + r.Width / 2 - mx, dy = r.Y + r.Height / 2 - my;
                double x = mx + dx * cos - dy * sin, y = my + dx * sin + dy * cos;
                return new((int)Math.Round((x - r.Width / 2) / scale), (int)Math.Round((y - r.Height / 2) / scale),
                    (int)Math.Round((x + r.Width / 2) / scale), (int)Math.Round((y + r.Height / 2) / scale));
            }
            var words = result.Lines.SelectMany(l => l.Words).Select(x => (x.Text, Upright(x.BoundingRect))).ToList();
            if (Pick(words) is not var (found, both)) continue;
            if (both) return found;
            all = all is Box a && Row(a, found) ? a.Union(found) : all ?? found;
        }
        return all;
    }

    static readonly Regex Number = new(@"^[\dOoIl|]{1,4}([.,]\d)?$");
    static readonly Regex Unit = new(@"^(fps|ms)[:.]?$", RegexOptions.IgnoreCase);
    static readonly Regex Joined = new(@"^([\dOoIl|]{1,4}([.,]\d)?(fps|ms)|(fps|ms)[:.]?\d{1,4})$", RegexOptions.IgnoreCase);

    // "16 ms   202 FPS", "FPS: 144" or "16ms": each unit with the number beside it, and the ones in the
    // same row taken together. A lone "FPS" or number is not a readout.
    static (Box At, bool Both)? Pick(List<(string Text, Box At)> words)
    {
        var parts = new List<(Box At, bool Fps)>();
        foreach (var (text, at) in words)
        {
            if (Joined.IsMatch(text) && text.Any(char.IsDigit)) parts.Add((at, Fps(text)));
            if (!Unit.IsMatch(text)) continue;
            var number = words.Where(o => Number.IsMatch(o.Text) && Row(o.At, at) && Apart(o.At, at) < at.Height * 2)
                .OrderBy(o => Apart(o.At, at)).Select(o => (Box?)o.At).FirstOrDefault();
            if (number is Box n) parts.Add((at.Union(n), Fps(text)));
        }
        if (parts.Count == 0) return null;
        // The highest one's row.
        var first = parts.OrderBy(p => p.At.Top).First().At;
        var row = parts.Where(p => Row(p.At, first)).ToList();
        return (row.Aggregate(first, (a, b) => a.Union(b.At)), row.Any(p => p.Fps) && row.Any(p => !p.Fps));

        static bool Fps(string text) => text.Contains("fps", StringComparison.OrdinalIgnoreCase);
        static int Apart(Box a, Box b) => Math.Max(0, Math.Max(a.Left, b.Left) - Math.Min(a.Right, b.Right));
    }

    static bool Row(Box a, Box b) => Math.Abs(a.MiddleY - b.MiddleY) <= Math.Max(a.Height, b.Height) / 2;

    // Enlarged, and with `above`, only what's at least that bright in every colour, black on white.
    static byte[] Prepare(byte[] bgra, int w, int h, int scale, int above)
    {
        if (scale == 1 && above == 0) return bgra;
        var o = new byte[w * scale * h * scale * 4];
        for (int y = 0; y < h * scale; y++)
        {
            int y0 = y / scale, y1 = Math.Min(h - 1, y0 + y % scale);
            for (int x = 0; x < w * scale; x++)
            {
                int x0 = x / scale, x1 = Math.Min(w - 1, x0 + x % scale), to = (y * w * scale + x) * 4;
                for (int c = 0; c < 3; c++)
                    o[to + c] = (byte)((bgra[(y0 * w + x0) * 4 + c] + bgra[(y0 * w + x1) * 4 + c] + bgra[(y1 * w + x0) * 4 + c] + bgra[(y1 * w + x1) * 4 + c]) / 4);
                o[to + 3] = 255;
                if (above == 0) continue;
                byte v = (byte)(Math.Min(o[to], Math.Min(o[to + 1], o[to + 2])) >= above ? 0 : 255);
                o[to] = o[to + 1] = o[to + 2] = v;
            }
        }
        return o;
    }

    // ---- The picture ----

    IntPtr device, context;  // ID3D11Device, ID3D11DeviceContext
    IDirect3DDevice? winrtDevice;
    long deviceLuid;

    // Parts of the window's next frame, as BGRA; null when it gives none (minimised, closing).
    async Task<List<byte[]>?> Capture(IntPtr hwnd, long luid, Box[] parts)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) return null;
        Open(luid);
        try { return await Picture(hwnd, parts).ConfigureAwait(false); }
        // The frame is as big as the screen: have the GPU's memory back now, not at the next look.
        finally { Flush(); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.20348")]
    async Task<List<byte[]>?> Picture(IntPtr hwnd, Box[] parts)
    {
        var item = GraphicsCaptureItem.TryCreateFromWindowId(new Windows.UI.WindowId((ulong)hwnd));
        if (item == null || item.Size.Width <= 0 || item.Size.Height <= 0) return null;
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
        using var session = pool.CreateCaptureSession(item);
        session.IsBorderRequired = false;
        session.IsCursorCaptureEnabled = false;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.FrameArrived += (_, _) => arrived.TrySetResult();
        session.StartCapture();
        if (await Task.WhenAny(arrived.Task, Task.Delay(1000)).ConfigureAwait(false) != arrived.Task) return null;
        using var frame = pool.TryGetNextFrame();
        if (frame == null) return null;
        using var surface = frame.Surface;
        return Copy(surface, parts);
    }

    // ID3D11DeviceContext::Flush, slot 111.
    unsafe void Flush()
    {
        if (context != IntPtr.Zero) ((delegate* unmanaged<IntPtr, void>)Slot(context, 111))(context);
    }

    unsafe List<byte[]>? Copy(IDirect3DSurface surface, Box[] parts)
    {
        IntPtr abi = MarshalInterface<IDirect3DSurface>.FromManaged(surface), access = IntPtr.Zero, texture = IntPtr.Zero;
        try
        {
            Check(Marshal.QueryInterface(abi, in IID_DxgiInterfaceAccess, out access));
            // IDirect3DDxgiInterfaceAccess::GetInterface, slot 3.
            Guid iid = IID_Texture2D;
            Check(((delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)Slot(access, 3))(access, &iid, &texture));
            Texture2DDesc whole;
            ((delegate* unmanaged<IntPtr, Texture2DDesc*, void>)Slot(texture, 10))(texture, &whole);  // GetDesc
            var pictures = new List<byte[]>();
            foreach (var p in parts)
            {
                if (p.Left < 0 || p.Top < 0 || p.Right > whole.Width || p.Bottom > whole.Height) return null;  // resized meanwhile
                pictures.Add(Copy(texture, p, whole.Format));
            }
            return pictures;
        }
        finally
        {
            if (texture != IntPtr.Zero) Marshal.Release(texture);
            if (access != IntPtr.Zero) Marshal.Release(access);
            Marshal.Release(abi);
        }
    }

    unsafe byte[] Copy(IntPtr texture, Box p, uint format)
    {
        var desc = new Texture2DDesc { Width = (uint)p.Width, Height = (uint)p.Height, MipLevels = 1, ArraySize = 1, Format = format, SampleCount = 1, Usage = 3 /* staging */, CpuAccess = 0x20000 /* read */ };
        IntPtr staging;
        Check(((delegate* unmanaged<IntPtr, Texture2DDesc*, void*, IntPtr*, int>)Slot(device, 5))(device, &desc, null, &staging));  // CreateTexture2D
        try
        {
            var box = new D3DBox { Left = (uint)p.Left, Top = (uint)p.Top, Front = 0, Right = (uint)p.Right, Bottom = (uint)p.Bottom, Back = 1 };
            // CopySubresourceRegion, Map, Unmap: slots 46, 14, 15.
            ((delegate* unmanaged<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, D3DBox*, void>)Slot(context, 46))(context, staging, 0, 0, 0, 0, texture, 0, &box);
            Mapped m;
            Check(((delegate* unmanaged<IntPtr, IntPtr, uint, int, uint, Mapped*, int>)Slot(context, 14))(context, staging, 0, 1 /* read */, 0, &m));
            var pixels = new byte[p.Width * p.Height * 4];
            for (int y = 0; y < p.Height; y++)
                new ReadOnlySpan<byte>((byte*)m.Data + y * m.RowPitch, p.Width * 4).CopyTo(pixels.AsSpan(y * p.Width * 4));
            ((delegate* unmanaged<IntPtr, IntPtr, uint, void>)Slot(context, 15))(context, staging, 0);
            return pixels;
        }
        finally { Marshal.Release(staging); }
    }

    // A Direct3D device on the display's GPU, kept while there's a game to look at.
    unsafe void Open(long luid)
    {
        if (device != IntPtr.Zero && deviceLuid == luid) return;
        Dispose();
        IntPtr adapter = Dxgi.Adapter(luid), dxgi = IntPtr.Zero, inspectable = IntPtr.Zero;
        try
        {
            IntPtr d, c;
            // The driver type is "unknown" when an adapter is given, else hardware; BGRA support.
            Check(D3D11CreateDevice(adapter, adapter == IntPtr.Zero ? 1 : 0, IntPtr.Zero, 0x20, null, 0, 7, &d, null, &c));
            (device, context, deviceLuid) = (d, c, luid);
            Check(Marshal.QueryInterface(device, in IID_DxgiDevice, out dxgi));
            Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi, &inspectable));
            winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        catch { Dispose(); throw; }
        finally
        {
            if (inspectable != IntPtr.Zero) Marshal.Release(inspectable);
            if (dxgi != IntPtr.Zero) Marshal.Release(dxgi);
            if (adapter != IntPtr.Zero) Marshal.Release(adapter);
        }
    }

    public void Dispose()
    {
        winrtDevice?.Dispose();
        winrtDevice = null;
        if (context != IntPtr.Zero) Marshal.Release(context);
        if (device != IntPtr.Zero) Marshal.Release(device);
        device = context = IntPtr.Zero;
    }

    // The window's inside, and its captured frame (a windowed game's has its title bar too), on the screen.
    static unsafe bool Client(IntPtr hwnd, out Box client, out Box frame)
    {
        client = frame = default;
        POINT at = default;
        if (IsIconic(hwnd) || !GetClientRect(hwnd, out var c) || !ClientToScreen(hwnd, ref at)) return false;
        client = new Box(at.X, at.Y, at.X + c.Right, at.Y + c.Bottom);
        frame = DwmGetWindowAttribute(hwnd, 9 /* extended frame bounds */, out var f, sizeof(RECT)) == 0 ? new Box(f.Left, f.Top, f.Right, f.Bottom) : client;
        return client.Width > 0 && client.Height > 0;
    }

    static unsafe void* Slot(IntPtr o, int i) => (*(void***)o)[i];
    static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    static readonly Guid IID_DxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    static readonly Guid IID_Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
    static readonly Guid IID_DxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

    struct Texture2DDesc { public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, Bind, CpuAccess, Misc; }
    struct D3DBox { public uint Left, Top, Front, Right, Bottom, Back; }
    unsafe struct Mapped { public void* Data; public uint RowPitch, DepthPitch; }
    struct RECT { public int Left, Top, Right, Bottom; }
    struct POINT { public int X, Y; }

    [DllImport("d3d11.dll")]
    static extern unsafe int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, int* levels, uint levelCount, uint sdk, IntPtr* device, int* level, IntPtr* context);
    [DllImport("d3d11.dll")] static extern unsafe int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgi, IntPtr* device);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out RECT r, int size);
}

// Where one game's readout is, from looks at it every few seconds: it takes two that agree to believe a new
// place, and the place is kept a while when it can't be read (a bright sky, a scoreboard over it, a loading screen).
public sealed class ReadoutTrack
{
    const int Hold = 20_000;  // ms

    Box? maybe;
    int agreed;
    long seen, next, since = Environment.TickCount64;

    public Box? At { get; private set; }
    public bool Busy { get; set; }
    public bool Due(long now) => !Busy && now >= next;

    // True when the readout has come, gone or moved.
    public bool Add(Look look, long now)
    {
        var before = At;
        if (look is { Read: true, At: Box b })
        {
            seen = now;
            if (At is Box a && Same(a, b)) maybe = null;
            else if (At is Box c && SameRow(c, b) && b.Left <= c.Left + c.Height && b.Right >= c.Right - c.Height)
            {
                // More of it than before: the rest of a readout only half read.
                At = c.Union(b);
                maybe = null;
            }
            else if (maybe is Box m && Same(m, b))
            {
                maybe = m.Union(b);
                // Less of the same one may just be a half read: be surer of that.
                bool less = At is Box d && SameRow(d, b) && b.Left >= d.Left - d.Height && b.Right <= d.Right + d.Height;
                if (++agreed >= (less ? 5 : 2)) { At = maybe; maybe = null; }
            }
            else { maybe = b; agreed = 1; }
        }
        else if (look.Read)
        {
            if (now - seen > 5_000) maybe = null;  // one missed look between two that agree is no matter
            if (At != null && now - seen > Hold) At = null;
        }
        // Soon again to confirm one or, in a game's first minute, to find it; else every 4 s, or 10 s in a game
        // that hasn't shown one for a minute.
        bool lately = now - since < 60_000 || now - seen < 60_000;
        next = now + (maybe != null || At == null && lately ? 900 : At == null ? 10_000 : 4_000);
        return At != before;
    }

    static bool SameRow(Box a, Box b) => Math.Abs(a.MiddleY - b.MiddleY) <= a.Height / 3;

    // A readout's ends move a little with its digits (9 ms, 120 ms).
    static bool Same(Box a, Box b) => SameRow(a, b) && Math.Abs(a.Left - b.Left) < a.Height * 2 && Math.Abs(a.Right - b.Right) < a.Height * 2;
}
