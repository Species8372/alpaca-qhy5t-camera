# ASCOM Alpaca server for the original QHY5T camera

A 64-bit Windows server that implements the ASCOM **ICameraV4** interface
over Alpaca. The camera is driven directly over USB. It was tested on an
original QHY5T, USB ID `1618:0910`, with the Micron/Aptina MT9T001 sensor.

This is an Alpaca driver. It does not install a traditional ASCOM COM
driver. It is for the original QHY5T, not the later QHY5T-II.

---

## Implemented ICameraV4 capabilities as of this driver version

| Capability | Supported |
|----------------------|-----------|
| BayerOffsetX | ✔ |
| BayerOffsetY | ✔ |
| BinX | ✔ |
| BinY | ✔ |
| CameraState | ✔ |
| CameraXSize | ✔ |
| CameraYSize | ✔ |
| CanAbortExposure | ✔ |
| CanAsymmetricBin | ✔ |
| CanFastReadout | ✘ |
| CanGetCoolerPower | ✘ |
| CanPulseGuide | ✔ |
| CanSetCCDTemperature | ✘ |
| CanStopExposure | ✘ |
| CCDTemperature | ✘ |
| CoolerOn | ✘ |
| CoolerPower | ✘ |
| ElectronsPerADU | ✘ |
| ExposureMax | ✔ |
| ExposureMin | ✔ |
| ExposureResolution | ✔ |
| FastReadout | ✘ |
| FullWellCapacity | ✘ |
| Gain | ✔ |
| GainMax | ✔ |
| GainMin | ✔ |
| Gains | ✘ |
| HasShutter | ✔ |
| HeatSinkTemperature | ✘ |
| ImageArray | ✔ |
| ImageReady | ✔ |
| IsPulseGuiding | ✔ |
| LastExposureDuration | ✔ |
| LastExposureStartTime | ✔ |
| MaxADU | ✔ |
| MaxBinX | ✔ |
| MaxBinY | ✔ |
| NumX | ✔ |
| NumY | ✔ |
| Offset | ✘ |
| OffsetMax | ✘ |
| OffsetMin | ✘ |
| Offsets | ✘ |
| PercentCompleted | ✔ |
| PixelSizeX | ✔ |
| PixelSizeY | ✔ |
| ReadoutMode | ✔ |
| ReadoutModes | ✔ |
| SensorName | ✔ |
| SensorType | ✔ |
| SetCCDTemperature | ✘ |
| StartX | ✔ |
| StartY | ✔ |
| SubExposureDuration | ✘ |
| AbortExposure | ✔ |
| PulseGuide | ✔ |
| StartExposure | ✔ |
| StopExposure | ✘ |

`HasShutter` returns false. `SensorName` returns `MT9T001`. The sensor is
a color Bayer sensor. SharpCap preview matched the GRBG pattern, which
this driver reports as `SensorType` 2 (RGGB) with `BayerOffsetX` 1 and
`BayerOffsetY` 0. Images are 8-bit, and `MaxADU` is 255. The only readout
mode is `Raw8`.

Binning is symmetric, 1x1 or 2x2. Sensor size is 2048 x 1536, and the
pixel size is 3.2 µm. Gain uses the numeric range 8 through 96.
Exposure runs from 0.01 s to 60 s. `ExposureResolution` is 0.001 s.
The 0.01 s minimum is the camera integration time. Full-frame readout
still takes longer than that short exposure.

`PulseGuide` accepts the four ASCOM directions and reports
`IsPulseGuiding` while a pulse is active. Conform Universal accepted
those guide calls. Mount motion on the RJ-12 guide port has not been
observed yet.

Tested on the original QHY5T.

---

## Architecture

| Path | Purpose |
|------|---------|
| `start-alpaca.ps1` | Build if needed and start the Alpaca server |
| `src/Qhy5t.Alpaca.Server` | Alpaca HTTP server, discovery, setup pages |
| `src/Qhy5t.Usb` | WinUSB access, firmware load, exposure, readout, guide pulses |
| `src/Qhy5t.Probe` | Local USB capture probe |
| `tools/Qhy5t.Firmware` | Writes `firmware\qhy5t.hex` from the installed `QHY5TDLL.dll` |

The server talks Alpaca. USB programming, firmware upload, and image
transfer stay in the USB library.

---

## Requirements

- Windows x64
- .NET 10 SDK
- The original QHY5T with the QHY WinUSB driver installed, so the camera
  appears as USB `VID_1618` and `PID_0910`

The QHY USB driver package is not part of this repository. The original
system driver is available as [qhy5tdrv.zip] (http://qhy.de/downloads/qhy5tdrv.zip). 
Installing it places `QHY5TDLL.dll` in `C:\Windows\SysWOW64`. That DLL contains the camera
firmware. `tools\Qhy5t.Firmware` reads those records and writes a local
`firmware\qhy5t.hex`. The generated hex file stays on this machine and is
not part of the repository.

The camera needs that firmware loaded into its Cypress FX2 controller
before imaging.

The WinUSB driver must already be installed. This server does not install
a COM ASCOM driver and does not replace the QHY USB driver.

---

## Configuration

The server reads optional command-line values:

| Argument | Default | Purpose |
|----------|---------|---------|
| `--firmware` | search for a local `qhy5t.hex` | Path to the firmware file |
| `--port` | `32324` | Alpaca HTTP port |
| `--discovery-port` | `32227` | Alpaca discovery UDP port |
| `--no-discovery` | discovery enabled | Disable UDP discovery |

If `--firmware` is omitted, the server looks for `firmware\qhy5t.hex`
and then for `qhy5tviewer-master\etc\qhyccd\qhy5t.hex` in the current
directory and its parents.

The HTTP server listens on `http://0.0.0.0`, so local clients can use
`http://127.0.0.1`. Discovery uses UDP 32227.

The camera unique ID is created on first start and stored in
`%LocalAppData%\Qhy5tAlpaca\camera-0.id`.

No extra camera setup values are required.

---

## Quick start

```powershell
.\start-alpaca.ps1
```

The script builds the Release server if needed, finds a local firmware
file, and starts the server. If no hex file is present, it generates
`firmware\qhy5t.hex` from the installed `QHY5TDLL.dll`. If PowerShell
blocks the script:

```powershell
powershell -ExecutionPolicy Bypass -File .\start-alpaca.ps1
```

To generate the hex file directly:

```powershell
dotnet build Qhy5t.sln -c Release
.\tools\Qhy5t.Firmware\bin\Release\net10.0\Qhy5t.Firmware.exe
```

To point at a firmware file explicitly:

```powershell
.\start-alpaca.ps1 -Firmware C:\path\to\qhy5t.hex
```

The same server can also be started directly:

```powershell
dotnet build Qhy5t.sln -c Release
dotnet run --project src/Qhy5t.Alpaca.Server -c Release -- --firmware C:\path\to\qhy5t.hex
```

Then open:

- Server setup: `http://127.0.0.1:32324/setup`
- Camera setup: `http://127.0.0.1:32324/setup/v1/camera/0/setup`

In an Alpaca client, choose the discovered camera `QHY5T`.

---

## Clients

SharpCap connected to this server and showed a live preview from the
QHY5T. NINA has not been tested yet.

---

## ASCOM conformance

Last tested with **Conform Universal 4.6.0.56430** on 2026-12-31 against
the live QHY5T:

| Check | Errors | Issues | Status |
|-------|:------:|:------:|:------:|
| Device conformance, QHY5T Camera #0 | 0 | 0 | PASS |
| Alpaca protocol | 0 | 0 | PASS |

Conform reported no errors, warnings or issues, and all timed members
returned within their target response times. The protocol test recorded
79 information messages and no issues.

---

## License

Apache License 2.0. See `LICENSE`.

The PDF files in `docs` are third-party documents and are not covered
by that license. See `docs/NOTICE`.
