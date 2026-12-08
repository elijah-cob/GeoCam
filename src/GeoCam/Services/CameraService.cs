using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace GeoCam.Services;

public sealed record CameraInfo(string Id, string Name, bool IsRear);

/// <summary>A still-photo size the active camera can deliver.</summary>
public sealed record PhotoResolution(uint Width, uint Height, object Format)
{
    public string Key => $"{Width}x{Height}";
    public double Megapixels => Width * (double)Height / 1_000_000;
    public string Label => $"{Width} × {Height}   ({Megapixels:0.#} MP, {Aspect})";

    private string Aspect
    {
        get
        {
            double r = Width / (double)Height;
            foreach (var (name, value) in new[] { ("16:9", 16 / 9.0), ("4:3", 4 / 3.0), ("3:2", 3 / 2.0), ("16:10", 16 / 10.0), ("1:1", 1.0) })
                if (Math.Abs(r - value) / value < 0.01) return name;
            return r.ToString("0.00:1");
        }
    }
}

/// <summary>
/// Wraps Windows.Media.Capture for an unpackaged WPF app: live preview via a frame reader,
/// full-resolution stills via CapturePhotoToStreamAsync.
/// </summary>
/// <remarks>
/// Cameras come in two shapes. Some expose a dedicated photo stream, whose resolution is set
/// independently of the preview. Many (including integrated laptop/tablet cameras) expose a single
/// shared stream, and stills are taken from it at whatever resolution it is running. In that case
/// the stream itself has to be switched to the chosen photo resolution; the preview is scaled down
/// by the frame reader so a high-resolution stream doesn't make the UI sluggish.
/// </remarks>
public sealed class CameraService : IAsyncDisposable
{
    /// <summary>Preview frames are scaled to fit within this width to keep the UI light.</summary>
    private const uint MaxPreviewWidth = 1280;

    private readonly Dispatcher _dispatcher;
    private MediaCapture? _capture;
    private MediaFrameSource? _source;
    private MediaFrameReader? _reader;
    private bool _dedicatedPhotoStream;
    private WriteableBitmap? _preview;
    private byte[]? _frameBuffer;
    private int _frameInFlight;

    public CameraService(Dispatcher dispatcher) => _dispatcher = dispatcher;

    /// <summary>Raised on the UI thread when the preview bitmap is (re)created.</summary>
    public event Action<WriteableBitmap>? PreviewChanged;

    public CameraInfo? Current { get; private set; }

    /// <summary>Photo sizes the active camera offers, largest first.</summary>
    public IReadOnlyList<PhotoResolution> Resolutions { get; private set; } = Array.Empty<PhotoResolution>();

    public PhotoResolution? CurrentResolution { get; private set; }

    public static async Task<IReadOnlyList<CameraInfo>> FindCamerasAsync()
    {
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        return devices
            .Select(d => new CameraInfo(d.Id, d.Name, d.EnclosureLocation?.Panel == Panel.Back))
            .ToList();
    }

    /// <param name="preferredResolutionKey">A <see cref="PhotoResolution.Key"/> to use if the camera offers it; otherwise the largest is used.</param>
    public async Task StartAsync(CameraInfo camera, string? preferredResolutionKey = null)
    {
        await StopAsync();

        var capture = new MediaCapture();
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            VideoDeviceId = camera.Id,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = MediaCaptureSharingMode.ExclusiveControl,
        });
        _capture = capture;
        Current = camera;

        // Prefer a dedicated preview pin so the preview never competes with the photo stream.
        _source = capture.FrameSources.Values
            .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
            .OrderBy(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview ? 0 : 1)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("This camera has no colour stream.");

        var photoProps = capture.VideoDeviceController.GetAvailableMediaStreamProperties(MediaStreamType.Photo);
        _dedicatedPhotoStream = capture.MediaCaptureSettings.PhotoCaptureSource == PhotoCaptureSource.Photo
                                && photoProps.Count > 0;

        Resolutions = _dedicatedPhotoStream
            ? DedupeBySize(photoProps.Select(p => p switch
              {
                  ImageEncodingProperties i => new PhotoResolution(i.Width, i.Height, p),
                  VideoEncodingProperties v => new PhotoResolution(v.Width, v.Height, p),
                  _ => null,
              }).OfType<PhotoResolution>(), _ => 0)
            : DedupeBySize(_source.SupportedFormats.Select(f =>
                  new PhotoResolution(f.VideoFormat.Width, f.VideoFormat.Height, f)), FormatPreference);

        if (_dedicatedPhotoStream && _source.Info.MediaStreamType == MediaStreamType.VideoPreview)
        {
            // Separate preview pin: keep it at a sensible size; the photo pin is set below.
            var previewFormat = _source.SupportedFormats
                .Where(f => f.VideoFormat.Width <= 1920)
                .OrderByDescending(f => f.VideoFormat.Width * f.VideoFormat.Height)
                .ThenByDescending(FrameRate)
                .FirstOrDefault();
            if (previewFormat != null) await _source.SetFormatAsync(previewFormat);
        }

        var resolution = Resolutions.FirstOrDefault(r => r.Key == preferredResolutionKey) ?? Resolutions.FirstOrDefault();
        if (resolution != null) await ApplyResolutionAsync(resolution);

        await StartReaderAsync();
    }

    /// <summary>Switches the photo size. On shared-stream cameras the preview restarts briefly.</summary>
    public async Task SetResolutionAsync(PhotoResolution resolution)
    {
        if (_capture == null) throw new InvalidOperationException("Camera is not running.");
        if (resolution == CurrentResolution) return;

        if (_dedicatedPhotoStream)
        {
            await ApplyResolutionAsync(resolution);
            return;
        }

        await StopReaderAsync();
        await ApplyResolutionAsync(resolution);
        await StartReaderAsync();
    }

    private async Task ApplyResolutionAsync(PhotoResolution resolution)
    {
        if (resolution.Format is MediaFrameFormat format)
            await _source!.SetFormatAsync(format);
        else
            await _capture!.VideoDeviceController.SetMediaStreamPropertiesAsync(
                MediaStreamType.Photo, (IMediaEncodingProperties)resolution.Format);
        CurrentResolution = resolution;
    }

    private async Task StartReaderAsync()
    {
        var f = _source!.CurrentFormat.VideoFormat;
        double scale = Math.Min(1.0, MaxPreviewWidth / (double)f.Width);
        var size = new BitmapSize
        {
            Width = (uint)Math.Round(f.Width * scale) & ~1u,   // keep even for NV12-backed conversions
            Height = (uint)Math.Round(f.Height * scale) & ~1u,
        };

        _reader = await _capture!.CreateFrameReaderAsync(_source, MediaEncodingSubtypes.Bgra8, size);
        _reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        _reader.FrameArrived += OnFrameArrived;

        var status = await _reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
            throw new InvalidOperationException($"Camera preview failed to start ({status}).");
    }

    private async Task StopReaderAsync()
    {
        if (_reader == null) return;
        _reader.FrameArrived -= OnFrameArrived;
        try { await _reader.StopAsync(); } catch { /* device may already be gone */ }
        _reader.Dispose();
        _reader = null;
    }

    /// <summary>One entry per size, largest first; <paramref name="rank"/> picks between formats of the same size (lower wins).</summary>
    private static List<PhotoResolution> DedupeBySize(IEnumerable<PhotoResolution> items, Func<PhotoResolution, double> rank) =>
        items.GroupBy(r => r.Key)
             .Select(g => g.OrderBy(rank).First())
             .OrderByDescending(r => (long)r.Width * r.Height)
             .ThenByDescending(r => r.Width)
             .ToList();

    // Same size offered in several formats: NV12 converts cheapest, then other uncompressed, then MJPG; then highest frame rate.
    private static double FormatPreference(PhotoResolution r)
    {
        var f = (MediaFrameFormat)r.Format;
        int subtypeRank = string.Equals(f.Subtype, MediaEncodingSubtypes.Nv12, StringComparison.OrdinalIgnoreCase) ? 0
            : string.Equals(f.Subtype, MediaEncodingSubtypes.Mjpg, StringComparison.OrdinalIgnoreCase) ? 2
            : 1;
        return subtypeRank * 1000 - FrameRate(f);
    }

    private static double FrameRate(MediaFrameFormat f) =>
        (double)f.FrameRate.Numerator / Math.Max(1u, f.FrameRate.Denominator);

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        // Drop frames while the UI is still painting the previous one.
        if (Interlocked.Exchange(ref _frameInFlight, 1) == 1) return;

        try
        {
            using var frameRef = sender.TryAcquireLatestFrame();
            var bitmap = frameRef?.VideoMediaFrame?.SoftwareBitmap;
            if (bitmap == null) { Interlocked.Exchange(ref _frameInFlight, 0); return; }

            int w = bitmap.PixelWidth, h = bitmap.PixelHeight, size = w * h * 4;
            if (_frameBuffer == null || _frameBuffer.Length != size) _frameBuffer = new byte[size];

            SoftwareBitmap? converted = null;
            try
            {
                var bgra = bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                    ? bitmap
                    : converted = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8);
                bgra.CopyToBuffer(_frameBuffer.AsBuffer());
            }
            finally { converted?.Dispose(); }

            var buffer = _frameBuffer;
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (_preview == null || _preview.PixelWidth != w || _preview.PixelHeight != h)
                    {
                        // Bgr32 ignores the alpha byte, which cameras often leave at 0.
                        _preview = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                        PreviewChanged?.Invoke(_preview);
                    }
                    _preview.WritePixels(new Int32Rect(0, 0, w, h), buffer, w * 4, 0);
                }
                finally { Interlocked.Exchange(ref _frameInFlight, 0); }
            });
        }
        catch
        {
            Interlocked.Exchange(ref _frameInFlight, 0);
        }
    }

    /// <summary>Captures a full-resolution JPEG from the active camera.</summary>
    public async Task<byte[]> CapturePhotoAsync()
    {
        if (_capture == null) throw new InvalidOperationException("Camera is not running.");

        using var stream = new InMemoryRandomAccessStream();
        await _capture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream);
        stream.Seek(0);

        using var ms = new MemoryStream();
        await stream.AsStreamForRead().CopyToAsync(ms);
        return ms.ToArray();
    }

    public async Task StopAsync()
    {
        await StopReaderAsync();
        _capture?.Dispose();
        _capture = null;
        _source = null;
        Current = null;
        CurrentResolution = null;
        Resolutions = Array.Empty<PhotoResolution>();
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
