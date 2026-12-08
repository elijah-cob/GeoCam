# GeoCam

Native Windows (WPF, .NET 8) camera app for the Dell Latitude 7350 Detachable. Takes a photo, burns the GPS coordinates, accuracy, position source and timestamp into the image, and writes the same data to standard EXIF GPS/date tags. Packaged as an MSI with WiX v5.

## Build

Prerequisites on a Windows 10/11 x64 build machine: the .NET 8 SDK. WiX is restored from NuGet automatically, so nothing else needs installing.

```powershell
.\build.ps1 -Version 1.0.0
```

Output: `artifacts\msi\GeoCam-1.0.0-x64.msi`. The app is published self-contained, so target devices don't need the .NET runtime.

For development, open `GeoCam.sln` in Visual Studio 2022 (or `dotnet run --project src\GeoCam`).

## Deploy

Per-machine install to `C:\Program Files\GeoCam` with a Start menu shortcut.

```powershell
msiexec /i GeoCam-1.0.0-x64.msi /qn          # silent (Intune / SCCM)
msiexec /x GeoCam-1.0.0-x64.msi /qn          # uninstall
```

For each release, bump `-Version`. Keep the `UpgradeCode` in `installer\Package.wxs` unchanged forever; that's what lets a new MSI replace the old one. Code-sign both the exe and MSI before wide rollout (placeholders in `build.ps1`), or SmartScreen will warn on manual installs.

## How location works on this device

The 7350 Detachable's GNSS receiver is on the optional WWAN card (DW5932e / Snapdragon X62) and is exposed only through the Windows location sensor driver, not an NMEA COM port. GeoCam uses `Windows.Devices.Geolocation`, which is the supported path.

- Units **with** WWAN: real GNSS fixes outdoors (source shows `GNSS`). Keep the Dell DW5932e firmware/GNSS driver current.
- Units **without** WWAN: Windows falls back to Wi-Fi or IP positioning (source shows `Wi-Fi` / `IP address`, accuracy typically tens to hundreds of metres, and needs a network). Check what the fleet was actually ordered with.

The stamp always includes accuracy and source so a photo can't silently pass off a Wi-Fi guess as a GNSS fix. If the last fix is more than 30 seconds old at capture, the stamp says so in yellow.

## Required Windows settings (push via Intune policy for the fleet)

- Settings › Privacy & security › **Location** › Location services on, and "Let desktop apps access your location" on.
- Settings › Privacy & security › **Camera** › "Let desktop apps access your camera" on.

The app shows a clear message if either is blocked.

## Output

Photos save to `%USERPROFILE%\Pictures\GeoCam\GeoCam_yyyyMMdd_HHmmss_fff.jpg`.

Resolution: the button next to "Switch camera" lists every photo size the active camera offers and defaults to the largest. The choice is remembered per camera in `%LOCALAPPDATA%\GeoCam\settings.json`. After each shot, the status text shows the actual pixel size saved. Many integrated cameras take stills from the same stream as the live preview, so on those cameras changing the resolution restarts the preview briefly. The preview is always scaled to 1280 px wide or less to keep the UI responsive.

Visible stamp (bottom-left): decimal coordinates, DMS coordinates, ±accuracy and source, local time with UTC offset, optional note.

EXIF written: GPSLatitude/Longitude (+Ref), GPSTimeStamp/GPSDateStamp (UTC, from the fix), GPSHPositioningError, DateTimeOriginal, OffsetTimeOriginal, Software, ImageDescription (note).

## Test on the device before rollout

1. Rear camera is selected by default; "Switch camera" toggles to the front.
1. The resolution button shows the rear camera's largest size, and "Saved · W×H" after a shot matches it.
2. Outdoors with WWAN: source reaches `GNSS` and accuracy drops under ~10 m within a minute or two of a cold start.
3. Open a saved photo's Properties › Details and confirm the GPS fields; drop one into QGIS or Google Earth to confirm the point lands correctly.
4. Take a photo with the tablet held in portrait (see known limitations).
5. Airplane mode / location off: photo still saves, stamped "Location unavailable".

## Known limitations / next steps

- **Orientation:** photos are saved in the camera sensor's native landscape orientation. If staff shoot in portrait, add rotation using `SimpleOrientationSensor` before stamping. Worth testing first.
- The camera's own EXIF (exposure, make/model) is not carried over because the image is re-encoded after stamping.
- No upload: photos stay local. Natural next step is pushing to Content Manager or S3 via an existing Windmill flow.
