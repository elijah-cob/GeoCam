using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GeoCam.Services;

/// <summary>
/// Burns a visible caption (coordinates, accuracy, source, timestamp, note) into the photo
/// and writes the same facts as standard EXIF tags so GIS and photo tools can read them.
/// Must run on an STA thread (see <see cref="StaThread"/>).
/// </summary>
public static class PhotoStamper
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static (byte[] Jpeg, int Width, int Height) Stamp(byte[] jpeg, GeoFix? fix, DateTimeOffset capturedAt, string? note)
    {
        BitmapSource source;
        using (var input = new MemoryStream(jpeg))
        {
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            source = decoder.Frames[0];
        }

        int w = source.PixelWidth, h = source.PixelHeight;
        var lines = BuildLines(fix, capturedAt, note);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(source, new Rect(0, 0, w, h));

            double em = Math.Max(14, Math.Min(w, h) * 0.032);
            double pad = em * 0.6;
            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

            var texts = lines.Select(l => new FormattedText(
                l.Text, Inv, FlowDirection.LeftToRight, typeface, em,
                l.Warning ? Brushes.Gold : Brushes.White, 1.0)).ToList();

            double blockH = texts.Sum(t => t.Height) + pad * 2;
            double blockW = Math.Min(w, texts.Max(t => t.WidthIncludingTrailingWhitespace) + pad * 2);
            double top = h - blockH;

            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), null, new Rect(0, top, blockW, blockH));

            double y = top + pad;
            foreach (var t in texts)
            {
                dc.DrawText(t, new Point(pad, y));
                y += t.Height;
            }
        }

        var rendered = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        var opaque = new FormatConvertedBitmap(rendered, PixelFormats.Bgr24, null, 0);

        var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
        encoder.Frames.Add(BitmapFrame.Create(opaque, null, ExifWriter.Build(fix, capturedAt, note), null));

        using var output = new MemoryStream();
        encoder.Save(output);
        return (output.ToArray(), w, h);
    }

    private static List<(string Text, bool Warning)> BuildLines(GeoFix? fix, DateTimeOffset t, string? note)
    {
        var lines = new List<(string, bool)>();

        if (fix is null)
        {
            lines.Add(("Location unavailable", true));
        }
        else
        {
            lines.Add(($"{fix.Latitude.ToString("F6", Inv)}, {fix.Longitude.ToString("F6", Inv)}", false));
            lines.Add(($"{ToDms(fix.Latitude, "N", "S")}  {ToDms(fix.Longitude, "E", "W")}", false));

            var age = t - fix.Timestamp;
            bool stale = age > StaleAfter;
            var detail = $"±{fix.AccuracyMeters.ToString("F0", Inv)} m · {fix.SourceLabel}";
            if (stale) detail += $" · fix {FormatAge(age)} old";
            lines.Add((detail, stale));
        }

        lines.Add(($"{t.ToString("yyyy-MM-dd HH:mm:ss", Inv)} (UTC{t.ToString("zzz", Inv)})", false));

        if (!string.IsNullOrWhiteSpace(note)) lines.Add((note.Trim(), false));
        return lines;
    }

    public static string ToDms(double value, string positive, string negative)
    {
        var (d, m, s) = SplitDms(Math.Abs(value), 1);
        return $"{d}°{m:00}'{s.ToString("00.0", Inv)}\"{(value >= 0 ? positive : negative)}";
    }

    /// <summary>Splits decimal degrees into D/M/S, carrying rounding overflow (e.g. 59.99" → next minute).</summary>
    internal static (int Deg, int Min, double Sec) SplitDms(double absDegrees, int secondDecimals)
    {
        int d = (int)absDegrees;
        double minutes = (absDegrees - d) * 60;
        int m = (int)minutes;
        double s = Math.Round((minutes - m) * 60, secondDecimals);
        if (s >= 60) { s = 0; m++; }
        if (m >= 60) { m = 0; d++; }
        return (d, m, s);
    }

    public static string FormatAge(TimeSpan age) =>
        age.TotalSeconds < 120 ? $"{(int)age.TotalSeconds}s"
        : age.TotalMinutes < 120 ? $"{(int)age.TotalMinutes} min"
        : $"{(int)age.TotalHours} h";
}

/// <summary>Builds JPEG EXIF metadata via WIC query paths.</summary>
internal static class ExifWriter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static BitmapMetadata Build(GeoFix? fix, DateTimeOffset capturedAt, string? note)
    {
        var md = new BitmapMetadata("jpg");

        md.SetQuery("/app1/ifd/{ushort=305}", "GeoCam");                                   // Software
        if (!string.IsNullOrWhiteSpace(note))
            md.SetQuery("/app1/ifd/{ushort=270}", note.Trim());                             // ImageDescription

        md.SetQuery("/app1/ifd/exif/{ushort=36867}", capturedAt.ToString("yyyy:MM:dd HH:mm:ss", Inv)); // DateTimeOriginal
        md.SetQuery("/app1/ifd/exif/{ushort=36881}", capturedAt.ToString("zzz", Inv));                // OffsetTimeOriginal

        if (fix != null)
        {
            md.SetQuery("/app1/ifd/gps/{ushort=0}", new byte[] { 2, 3, 0, 0 });              // GPSVersionID
            md.SetQuery("/app1/ifd/gps/{ushort=1}", fix.Latitude >= 0 ? "N" : "S");
            md.SetQuery("/app1/ifd/gps/{ushort=2}", ToRationalDms(fix.Latitude));
            md.SetQuery("/app1/ifd/gps/{ushort=3}", fix.Longitude >= 0 ? "E" : "W");
            md.SetQuery("/app1/ifd/gps/{ushort=4}", ToRationalDms(fix.Longitude));

            var utc = fix.Timestamp.UtcDateTime;
            md.SetQuery("/app1/ifd/gps/{ushort=7}", new[]                                     // GPSTimeStamp (UTC)
            {
                Rational(utc.Hour, 1),
                Rational(utc.Minute, 1),
                Rational(utc.Second * 1000 + utc.Millisecond, 1000),
            });
            md.SetQuery("/app1/ifd/gps/{ushort=29}", utc.ToString("yyyy:MM:dd", Inv));       // GPSDateStamp
            md.SetQuery("/app1/ifd/gps/{ushort=31}",                                          // GPSHPositioningError
                Rational((long)Math.Round(fix.AccuracyMeters * 100), 100));
        }

        return md;
    }

    // WIC represents an unsigned RATIONAL as UInt64: low 32 bits numerator, high 32 bits denominator.
    private static ulong Rational(long numerator, long denominator) =>
        ((ulong)(uint)denominator << 32) | (uint)numerator;

    private static ulong[] ToRationalDms(double degrees)
    {
        var (d, m, s) = PhotoStamper.SplitDms(Math.Abs(degrees), 4);
        return new[] { Rational(d, 1), Rational(m, 1), Rational((long)Math.Round(s * 10000), 10000) };
    }
}

/// <summary>Runs WPF rendering work on a dedicated STA thread so the UI stays responsive.</summary>
internal static class StaThread
{
    public static Task<T> RunAsync<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
