using Windows.Devices.Geolocation;

namespace GeoCam.Services;

public sealed record GeoFix(
    double Latitude,
    double Longitude,
    double AccuracyMeters,
    PositionSource Source,
    DateTimeOffset Timestamp)
{
    public string SourceLabel => Source switch
    {
        PositionSource.Satellite => "GNSS",
        PositionSource.WiFi => "Wi-Fi",
        PositionSource.Cellular => "Cellular",
        PositionSource.IPAddress => "IP address",
        _ => Source.ToString(),
    };
}

/// <summary>
/// Uses the Windows location service. On the Latitude 7350 Detachable the GNSS receiver
/// lives on the WWAN card and is exposed only through this API (no NMEA/COM port).
/// Without WWAN, Windows falls back to Wi-Fi/IP positioning.
/// </summary>
public sealed class LocationService : IDisposable
{
    private Geolocator? _geolocator;

    public GeoFix? LastFix { get; private set; }
    public PositionStatus Status { get; private set; } = PositionStatus.NotInitialized;

    /// <summary>Raised on a background thread whenever the fix or status changes.</summary>
    public event Action? Changed;

    public async Task<GeolocationAccessStatus> StartAsync()
    {
        var access = await Geolocator.RequestAccessAsync();
        if (access != GeolocationAccessStatus.Allowed) return access;

        _geolocator = new Geolocator
        {
            DesiredAccuracyInMeters = 5,   // <= 100 m requests high accuracy (GNSS)
            ReportInterval = 1000,
        };
        _geolocator.PositionChanged += OnPositionChanged;
        _geolocator.StatusChanged += OnStatusChanged;

        try
        {
            Update(await _geolocator.GetGeopositionAsync(
                maximumAge: TimeSpan.FromSeconds(10),
                timeout: TimeSpan.FromSeconds(30)));
        }
        catch
        {
            // No initial fix yet (e.g. cold GNSS start indoors). PositionChanged will catch up.
        }

        return access;
    }

    private void OnPositionChanged(Geolocator sender, PositionChangedEventArgs e) => Update(e.Position);

    private void OnStatusChanged(Geolocator sender, StatusChangedEventArgs e)
    {
        Status = e.Status;
        Changed?.Invoke();
    }

    private void Update(Geoposition position)
    {
        var c = position.Coordinate;
        LastFix = new GeoFix(
            c.Point.Position.Latitude,
            c.Point.Position.Longitude,
            c.Accuracy,
            c.PositionSource,
            c.Timestamp);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_geolocator == null) return;
        _geolocator.PositionChanged -= OnPositionChanged;
        _geolocator.StatusChanged -= OnStatusChanged;
        _geolocator = null;
    }
}
