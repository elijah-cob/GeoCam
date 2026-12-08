using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GeoCam.Services;
using Windows.Devices.Geolocation;

namespace GeoCam;

public partial class MainWindow : Window
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly CameraService _camera;
    private readonly LocationService _location = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly string _saveFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "GeoCam");

    private IReadOnlyList<CameraInfo> _cameras = Array.Empty<CameraInfo>();
    private string? _lastPhotoPath;
    private bool _locationDenied;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();

        _camera = new CameraService(Dispatcher);
        _camera.PreviewChanged += bmp => PreviewImage.Source = bmp;
        _location.Changed += () => Dispatcher.InvokeAsync(UpdateGpsStatus);

        _clock.Tick += (_, _) =>
        {
            ClockText.Text = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv);
            UpdateGpsStatus(); // keeps the "stale" indicator honest between fixes
        };

        Loaded += OnLoaded;
        Closed += OnClosed;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_saveFolder);
        _clock.Start();

        var locationTask = StartLocationAsync();
        await StartCameraAsync();
        await locationTask;
    }

    // ---------- Camera ----------

    private async Task StartCameraAsync(CameraInfo? specific = null)
    {
        CaptureButton.IsEnabled = false;
        SwitchCameraButton.IsEnabled = false;
        ResolutionButton.IsEnabled = false;
        CameraMessage.Text = "Starting camera…";

        try
        {
            if (_cameras.Count == 0) _cameras = await CameraService.FindCamerasAsync();
            if (_cameras.Count == 0)
            {
                CameraMessage.Text = "No camera found.";
                return;
            }

            var camera = specific ?? _cameras.FirstOrDefault(c => c.IsRear) ?? _cameras[0];
            await _camera.StartAsync(camera, _settings.PhotoResolutions.GetValueOrDefault(camera.Id));

            CameraMessage.Text = "";
            CaptureButton.IsEnabled = true;
            SwitchCameraButton.IsEnabled = _cameras.Count > 1;
            SwitchCameraButton.Content = camera.IsRear ? "Rear camera ⟳" : "Front camera ⟳";
            UpdateResolutionButton();
        }
        catch (UnauthorizedAccessException)
        {
            CameraMessage.Text = "Camera access is blocked.\n" +
                "Settings › Privacy & security › Camera › turn on “Let desktop apps access your camera”.";
        }
        catch (Exception ex)
        {
            CameraMessage.Text = $"Camera error: {ex.Message}";
        }
    }

    private async void SwitchCamera_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _cameras.Count < 2) return;
        int index = _cameras.ToList().FindIndex(c => c.Id == _camera.Current?.Id);
        await StartCameraAsync(_cameras[(index + 1) % _cameras.Count]);
    }

    private void UpdateResolutionButton()
    {
        var r = _camera.CurrentResolution;
        ResolutionButton.Content = r == null ? "Resolution" : $"{r.Width}×{r.Height}";
        ResolutionButton.IsEnabled = _camera.Resolutions.Count > 1;
    }

    private void Resolution_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _camera.Resolutions.Count == 0) return;

        ResolutionMenu.Items.Clear();
        foreach (var r in _camera.Resolutions)
        {
            var item = new System.Windows.Controls.MenuItem
            {
                Header = r.Label,
                IsCheckable = true,
                IsChecked = r == _camera.CurrentResolution,
            };
            item.Click += async (_, _) => await ChangeResolutionAsync(r);
            ResolutionMenu.Items.Add(item);
        }
        ResolutionMenu.PlacementTarget = ResolutionButton;
        ResolutionMenu.IsOpen = true;
    }

    private async Task ChangeResolutionAsync(PhotoResolution resolution)
    {
        if (_busy || _camera.Current is not { } camera) return;
        _busy = true;
        CaptureButton.IsEnabled = false;
        ResolutionButton.IsEnabled = false;

        try
        {
            await _camera.SetResolutionAsync(resolution);
            _settings.PhotoResolutions[camera.Id] = resolution.Key;
            _settings.Save();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"The camera didn't accept {resolution.Width}×{resolution.Height}.\n\n{ex.Message}",
                "Couldn't change resolution", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _busy = false;
            CaptureButton.IsEnabled = _camera.Current != null;
            UpdateResolutionButton();
        }
    }

    // ---------- Location ----------

    private async Task StartLocationAsync()
    {
        try
        {
            var access = await _location.StartAsync();
            _locationDenied = access != GeolocationAccessStatus.Allowed;
        }
        catch
        {
            _locationDenied = true;
        }
        UpdateGpsStatus();
    }

    private void UpdateGpsStatus()
    {
        if (_locationDenied)
        {
            GpsDot.Fill = Brushes.Red;
            GpsText.Text = "Location blocked — Settings › Privacy & security › Location › allow desktop apps";
            return;
        }

        var fix = _location.LastFix;
        if (fix is null)
        {
            GpsDot.Fill = Brushes.Gray;
            GpsText.Text = _location.Status == PositionStatus.Disabled
                ? "Location services are turned off"
                : "Waiting for location…";
            return;
        }

        var age = DateTimeOffset.Now - fix.Timestamp;
        bool stale = age > PhotoStamper.StaleAfter;

        GpsDot.Fill = stale ? Brushes.Orange
            : fix.AccuracyMeters <= 20 ? Brushes.LimeGreen
            : Brushes.Gold;

        GpsText.Text =
            $"{fix.Latitude.ToString("F6", Inv)}, {fix.Longitude.ToString("F6", Inv)}   " +
            $"±{fix.AccuracyMeters.ToString("F0", Inv)} m · {fix.SourceLabel}" +
            (stale ? $" · last fix {PhotoStamper.FormatAge(age)} ago" : "");
    }

    // ---------- Capture ----------

    private async void Capture_Click(object sender, RoutedEventArgs e) => await CaptureAsync();

    private async Task CaptureAsync()
    {
        if (_busy || !CaptureButton.IsEnabled) return;
        _busy = true;
        CaptureButton.IsEnabled = false;

        try
        {
            // Snapshot time and fix at the moment of the tap, not after encoding.
            var capturedAt = DateTimeOffset.Now;
            var fix = _location.LastFix;
            var note = NoteBox.Text;

            Flash();
            var raw = await _camera.CapturePhotoAsync();

            SavedText.Text = "Saving…";
            var stamped = await StaThread.RunAsync(() => PhotoStamper.Stamp(raw, fix, capturedAt, note));

            var path = Path.Combine(_saveFolder, $"GeoCam_{capturedAt.ToString("yyyyMMdd_HHmmss_fff", Inv)}.jpg");
            await File.WriteAllBytesAsync(path, stamped.Jpeg);

            _lastPhotoPath = path;
            LastPhotoThumb.Source = LoadThumbnail(path);
            SavedText.Text = $"Saved · {stamped.Width}×{stamped.Height}";
        }
        catch (Exception ex)
        {
            SavedText.Text = "";
            MessageBox.Show(this, ex.Message, "Couldn't take photo", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            CaptureButton.IsEnabled = _camera.Current != null;
        }
    }

    private void Flash() =>
        FlashOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.7, 0, TimeSpan.FromMilliseconds(250)));

    private static BitmapImage LoadThumbnail(string path)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad; // don't keep the file locked
        img.DecodePixelWidth = 200;
        img.UriSource = new Uri(path);
        img.EndInit();
        img.Freeze();
        return img;
    }

    private void LastPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPhotoPath != null && File.Exists(_lastPhotoPath))
            Process.Start(new ProcessStartInfo(_lastPhotoPath) { UseShellExecute = true });
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(_saveFolder) { UseShellExecute = true });

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && !NoteBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            await CaptureAsync();
        }
    }

    private async void OnClosed(object? sender, EventArgs e)
    {
        _clock.Stop();
        _location.Dispose();
        await _camera.DisposeAsync();
    }
}
