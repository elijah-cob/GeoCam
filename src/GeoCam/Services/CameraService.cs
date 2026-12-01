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

/// <summary>
/// Wraps Windows.Media.Capture for an unpackaged WPF app: live preview via a frame reader,
/// full-resolution stills via CapturePhotoToStreamAsync.
/// </summary>
public sealed class CameraService : IAsyncDisposable
{
    private readonly Dispatcher _dispatcher;
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private WriteableBitmap? _preview;
    private byte[]? _frameBuffer;
    private int _frameInFlight;

    public CameraService(Dispatcher dispatcher) => _dispatcher = dispatcher;

    /// <summary>Raised on the UI thread when the preview bitmap is (re)created.</summary>
    public event Action<WriteableBitmap>? PreviewChanged;

    public CameraInfo? Current { get; private set; }

    public static async Task<IReadOnlyList<CameraInfo>> FindCamerasAsync()
    {
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        return devices
            .Select(d => new CameraInfo(d.Id, d.Name, d.EnclosureLocation?.Panel == Panel.Back))
            .ToList();
    }

    public async Task StartAsync(CameraInfo camera)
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

        // Prefer a dedicated preview pin so we never reduce the still-photo resolution.
        var source = capture.FrameSources.Values
            .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
            .OrderBy(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview ? 0 : 1)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("This camera has no colour stream.");

        if (source.Info.MediaStreamType == MediaStreamType.VideoPreview)
        {
            var format = source.SupportedFormats
                .Where(f => f.VideoFormat.Width <= 1920)
                .OrderByDescending(f => f.VideoFormat.Width * f.VideoFormat.Height)
                .ThenByDescending(f => (double)f.FrameRate.Numerator / Math.Max(1u, f.FrameRate.Denominator))
                .FirstOrDefault();
            if (format != null) await source.SetFormatAsync(format);
        }

        _reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        _reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        _reader.FrameArrived += OnFrameArrived;

        var status = await _reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
            throw new InvalidOperationException($"Camera preview failed to start ({status}).");
    }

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
        if (_reader != null)
        {
            _reader.FrameArrived -= OnFrameArrived;
            try { await _reader.StopAsync(); } catch { /* device may already be gone */ }
            _reader.Dispose();
            _reader = null;
        }
        _capture?.Dispose();
        _capture = null;
        Current = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
