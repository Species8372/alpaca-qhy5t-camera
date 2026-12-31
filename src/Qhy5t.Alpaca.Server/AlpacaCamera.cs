using Qhy5t.Usb;

namespace Qhy5t.Alpaca.Server;

internal sealed class AlpacaCamera : IDisposable
{
    public const int SensorWidth = Qhy5tCamera.SensorWidth;
    public const int SensorHeight = Qhy5tCamera.SensorHeight;
    public const int GainMinValue = 8;
    public const int GainMaxValue = 96;
    public const double ExposureMinSeconds = 0.01;
    public const double ExposureMaxSeconds = 60.0;

    private readonly string firmwarePath;
    private readonly object gate = new();
    private Qhy5tCamera? camera;
    private int connections;
    private int cameraState;
    private bool imageReady;
    private int[,]? image;
    private double? lastDuration;
    private string? lastStart;
    private int bin = 1;
    private int startX;
    private int startY;
    private int numX = SensorWidth;
    private int numY = SensorHeight;
    private int gain = GainMinValue;
    private double lastRequestedDuration = 0.2;
    private DateTime exposureStartedUtc;
    private CancellationTokenSource? exposure;
    private Task? capture;
    private string? lastError;
    private DateTime pulseUntilUtc;

    public AlpacaCamera(string firmwarePath) => this.firmwarePath = firmwarePath;

    public bool Connected
    {
        get { lock (gate) return camera != null && connections > 0; }
    }

    public bool UsbOpen
    {
        get { lock (gate) return camera != null; }
    }

    public void HoldUsb()
    {
        lock (gate)
            EnsureUsbOpen();
    }

    public object Get(string member) => member switch
    {
        "connected" => Connected,
        "connecting" => false,
        "name" => "QHY5T",
        "description" => "QHY5T USB camera",
        "driverinfo" => "QHY5T 64-bit Alpaca camera",
        "driverversion" => "0.1.0",
        "interfaceversion" => 4,
        "supportedactions" => Array.Empty<string>(),
        "devicestate" => DeviceState(),
        _ => GetConnected(member)
    };

    public void Put(string member, IReadOnlyDictionary<string, string> values)
    {
        switch (member)
        {
            case "connected":
                SetConnected(ParseBool(values, "Connected"));
                return;
            case "binx":
                RequireConnected();
                SetBin(ParseInt(values, "BinX"));
                return;
            case "biny":
                RequireConnected();
                SetBin(ParseInt(values, "BinY"));
                return;
            case "startx":
                RequireConnected();
                startX = ParseInt(values, "StartX");
                imageReady = false;
                return;
            case "starty":
                RequireConnected();
                startY = ParseInt(values, "StartY");
                imageReady = false;
                return;
            case "numx":
                RequireConnected();
                numX = ParseInt(values, "NumX");
                imageReady = false;
                return;
            case "numy":
                RequireConnected();
                numY = ParseInt(values, "NumY");
                imageReady = false;
                return;
            case "gain":
                RequireConnected();
                SetGain(ParseInt(values, "Gain"));
                return;
            default:
                throw AlpacaException.NotImplemented(member);
        }
    }

    public void Invoke(string member, IReadOnlyDictionary<string, string> values)
    {
        switch (member)
        {
            case "connect":
                SetConnected(true);
                return;
            case "disconnect":
                SetConnected(false);
                return;
            case "startexposure":
                StartExposure(ParseDouble(values, "Duration"), ParseBool(values, "Light"));
                return;
            case "abortexposure":
                AbortExposure();
                return;
            case "stopexposure":
                throw AlpacaException.NotImplemented("StopExposure");
            case "pulseguide":
                PulseGuide(ParseInt(values, "Direction"), ParseInt(values, "Duration"));
                return;
            default:
                throw AlpacaException.NotImplemented(member);
        }
    }

    public int[,] RequireImage()
    {
        RequireConnected();
        if (!imageReady || image == null)
            throw AlpacaException.InvalidOperation("ImageArray is unavailable because ImageReady is false.");
        return image;
    }

    public void Dispose()
    {
        try { AbortExposure(); }
        catch (Exception) { }
        lock (gate)
        {
            camera?.Dispose();
            camera = null;
            connections = 0;
            imageReady = false;
            image = null;
            cameraState = 0;
        }
    }

    private object GetConnected(string member)
    {
        if (member is not ("name" or "description" or "driverinfo" or "driverversion" or "interfaceversion" or "supportedactions"))
            RequireConnected();

        return member switch
        {
            "binx" => bin,
            "biny" => bin,
            "camerastate" => cameraState,
            "cameraxsize" => SensorWidth,
            "cameraysize" => SensorHeight,
            "canabortexposure" => true,
            "canasymmetricbin" => false,
            "canfastreadout" => false,
            "cangetcoolerpower" => false,
            "canpulseguide" => true,
            "cansetccdtemperature" => false,
            "canstopexposure" => false,
            "ccdtemperature" => throw AlpacaException.NotImplemented(member),
            "exposuremax" => ExposureMaxSeconds,
            "exposuremin" => ExposureMinSeconds,
            "exposureresolution" => 0.001,
            "hasshutter" => false,
            "imagearray" => ToJson(RequireImage()),
            "imagearrayvariant" => ToJson(RequireImage()),
            "imageready" => imageReady,
            "lastexposureduration" => lastDuration ?? throw AlpacaException.InvalidOperation("No exposure has completed."),
            "lastexposurestarttime" => lastStart ?? throw AlpacaException.InvalidOperation("No exposure has completed."),
            "maxadu" => 255,
            "maxbinx" => 2,
            "maxbiny" => 2,
            "numx" => numX,
            "numy" => numY,
            "pixelsizex" => 3.2,
            "pixelsizey" => 3.2,
            "gain" => gain,
            "gainmax" => GainMaxValue,
            "gainmin" => GainMinValue,
            "sensorname" => "MT9T001",
            "sensortype" => 2,
            // GRBG is RGGB shifted one pixel in X. SharpCap preview matched Force GRBG.
            "bayeroffsetx" => 1,
            "bayeroffsety" => 0,
            "startx" => startX,
            "starty" => startY,
            "percentcompleted" => PercentCompleted(),
            "cooleron" => false,
            "ispulseguiding" => IsPulseGuiding(),
            "readoutmode" => 0,
            "readoutmodes" => new[] { "Raw8" },
            "electronsperadu" or "fullwellcapacity" or "heatsinktemperature" or "coolerpower" or
            "setccdtemperature" or "offset" or "offsetmin" or "offsetmax" or "offsets" or
            "gains" or "fastreadout" or "subexposureduration"
                => throw AlpacaException.NotImplemented(member),
            _ => throw AlpacaException.NotImplemented(member)
        };
    }

    private object DeviceState()
    {
        var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        if (!Connected)
            return new object[] { new { Name = "TimeStamp", Value = stamp } };
        return new object[]
        {
            new { Name = "CameraState", Value = cameraState },
            new { Name = "ImageReady", Value = imageReady },
            new { Name = "IsPulseGuiding", Value = IsPulseGuiding() },
            new { Name = "PercentCompleted", Value = PercentCompleted() },
            new { Name = "TimeStamp", Value = stamp }
        };
    }

    private int PercentCompleted()
    {
        if (cameraState != 2)
            return imageReady ? 100 : 0;
        var elapsed = (DateTime.UtcNow - exposureStartedUtc).TotalSeconds;
        if (lastRequestedDuration <= 0)
            return 0;
        return Math.Clamp((int)Math.Round(100.0 * elapsed / lastRequestedDuration), 0, 99);
    }

    private void SetConnected(bool value)
    {
        if (value)
        {
            lock (gate)
            {
                if (connections > 0)
                {
                    connections++;
                    return;
                }
                try
                {
                    EnsureUsbOpen();
                }
                catch (Exception ex)
                {
                    throw AlpacaException.Driver(OpenFailureMessage(ex));
                }
                connections = 1;
                bin = 1;
                ResetFrame();
                imageReady = false;
                image = null;
                lastDuration = null;
                lastStart = null;
                lastError = null;
            }
            return;
        }

        bool lastClient;
        lock (gate)
        {
            if (connections == 0)
                return;
            connections--;
            lastClient = connections == 0;
        }
        if (!lastClient)
            return;

        AbortExposure();
        lock (gate)
        {
            imageReady = false;
            image = null;
            lastDuration = null;
            lastStart = null;
            cameraState = 0;
            pulseUntilUtc = DateTime.MinValue;
        }
    }

    private void PulseGuide(int direction, int durationMs)
    {
        RequireConnected();
        if (direction is < 0 or > 3)
            throw AlpacaException.InvalidValue("Direction must be 0 (North), 1 (South), 2 (East), or 3 (West).");
        if (durationMs < 0)
            throw AlpacaException.InvalidValue("Duration must be zero or greater.");

        // Direction bits come from the QGVideo guide buttons: DEC+ 0x40, DEC- 0x80,
        // RA+ 0x10. RA- uses the remaining code 0x20.
        ushort command = direction switch
        {
            0 => 0x40,
            1 => 0x80,
            2 => 0x10,
            _ => 0x20
        };

        lock (gate)
        {
            try
            {
                EnsureUsbOpen();
                var localCamera = camera ?? throw AlpacaException.NotConnected();
                localCamera.PulseGuide(command, durationMs);
                pulseUntilUtc = DateTime.UtcNow.AddMilliseconds(durationMs);
            }
            catch (AlpacaException)
            {
                throw;
            }
            catch (Exception ex)
            {
                DropDeadUsb();
                throw AlpacaException.Driver(ex.Message);
            }
        }
    }

    private bool IsPulseGuiding()
    {
        lock (gate)
            return DateTime.UtcNow < pulseUntilUtc;
    }

    private void SetBin(int value)
    {
        if (value is not (1 or 2))
            throw AlpacaException.InvalidValue("Binning must be 1 or 2.");
        if (cameraState == 2)
            throw AlpacaException.InvalidOperation("Cannot change binning during an exposure.");
        bin = value;
        ResetFrame();
        imageReady = false;
    }

    private void SetGain(int value)
    {
        if (value < GainMinValue || value > GainMaxValue)
            throw AlpacaException.InvalidValue($"Gain must be between {GainMinValue} and {GainMaxValue}.");
        gain = value;
    }

    private void ResetFrame()
    {
        startX = 0;
        startY = 0;
        numX = SensorWidth / bin;
        numY = SensorHeight / bin;
    }

    private void StartExposure(double duration, bool light)
    {
        RequireConnected();
        if (!light)
            throw AlpacaException.InvalidValue("The QHY5T has no shutter, so dark frames are not a separate mode.");
        if (duration < ExposureMinSeconds || duration > ExposureMaxSeconds)
            throw AlpacaException.InvalidValue("Duration must be between 0.01 and 60 seconds.");
        ValidateFrame();
        lock (gate)
        {
            try
            {
                EnsureUsbOpen();
            }
            catch (Exception ex)
            {
                throw AlpacaException.Driver(OpenFailureMessage(ex));
            }
            if (cameraState == 5)
            {
                cameraState = 0;
                lastError = null;
            }
            if (cameraState == 2)
                throw AlpacaException.InvalidOperation("An exposure is already in progress.");
            imageReady = false;
            image = null;
            lastError = null;
            lastRequestedDuration = duration;
            exposureStartedUtc = DateTime.UtcNow;
            lastStart = exposureStartedUtc.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
            cameraState = 2;
            exposure = new CancellationTokenSource();
            var token = exposure.Token;
            int localBin = bin, localStartX = startX, localStartY = startY, localNumX = numX, localNumY = numY, localGain = gain;
            capture = Task.Run(() => Capture(duration, localBin, localStartX, localStartY, localNumX, localNumY, localGain, token), token);
        }
    }

    private void Capture(double duration, int localBin, int localStartX, int localStartY, int localNumX, int localNumY, int localGain, CancellationToken token)
    {
        try
        {
            Qhy5tCamera localCamera;
            lock (gate)
                localCamera = camera ?? throw AlpacaException.NotConnected();

            int exposureMs = Math.Clamp((int)Math.Round(duration * 1000.0), 10, 60000);
            ushort register = (ushort)localGain;
            localCamera.Program(
                exposureMs,
                localStartX * localBin,
                localStartY * localBin,
                localNumX * localBin,
                localNumY * localBin,
                register, register, register, register,
                localBin);
            token.ThrowIfCancellationRequested();
            var raw = localCamera.CaptureImage();
            token.ThrowIfCancellationRequested();

            var pixels = new int[localCamera.Width, localCamera.Height];
            for (int y = 0; y < localCamera.Height; y++)
            {
                for (int x = 0; x < localCamera.Width; x++)
                    pixels[x, y] = raw[y * localCamera.Width + x];
            }

            lock (gate)
            {
                image = pixels;
                imageReady = true;
                lastDuration = duration;
                cameraState = 0;
            }
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                cameraState = 0;
                imageReady = false;
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                lastError = ex.Message;
                cameraState = 5;
                imageReady = false;
                DropDeadUsb();
            }
        }
    }

    private void AbortExposure()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (gate)
        {
            cts = exposure;
            task = capture;
            try
            {
                camera?.CancelExposure();
            }
            catch (Exception)
            {
                DropDeadUsb();
            }
        }
        cts?.Cancel();
        try { task?.Wait(5000); }
        catch (AggregateException) { }
        lock (gate)
        {
            if (cameraState == 2)
                cameraState = 0;
            imageReady = false;
        }
    }

    private void ValidateFrame()
    {
        int maxX = SensorWidth / bin;
        int maxY = SensorHeight / bin;
        if (startX < 0 || startY < 0 || numX < 1 || numY < 1 || startX + numX > maxX || startY + numY > maxY)
            throw AlpacaException.InvalidValue("The requested subframe is outside the current binned sensor.");
    }

    private void EnsureUsbOpen()
    {
        if (camera != null && camera.IsResponsive())
            return;

        DropDeadUsb();
        camera = new Qhy5tCamera(firmwarePath);
        try
        {
            camera.Open();
        }
        catch
        {
            camera.Dispose();
            camera = null;
            throw;
        }
    }

    private void DropDeadUsb()
    {
        if (camera == null)
            return;
        if (camera.IsResponsive())
            return;
        try { camera.Dispose(); }
        catch (Exception) { }
        camera = null;
    }

    private void RequireConnected()
    {
        if (!Connected)
            throw AlpacaException.NotConnected();
    }

    private static int[][] ToJson(int[,] pixels)
    {
        int width = pixels.GetLength(0), height = pixels.GetLength(1);
        var columns = new int[width][];
        for (int x = 0; x < width; x++)
        {
            columns[x] = new int[height];
            for (int y = 0; y < height; y++)
                columns[x][y] = pixels[x, y];
        }
        return columns;
    }

    private static string OpenFailureMessage(Exception error)
    {
        var detail = error.InnerException?.Message ?? error.Message;
        if (string.IsNullOrWhiteSpace(detail))
            return "The QHY5T could not be opened.";
        if (detail.Contains("Win32 5", StringComparison.Ordinal))
            return detail + " The camera USB device is already open. Close SharpCap, start this server so it can hold the camera, then open SharpCap.";
        return detail;
    }

    private static bool ParseBool(IReadOnlyDictionary<string, string> values, string name)
    {
        if (!values.TryGetValue(name, out string? text))
            throw AlpacaException.InvalidValue($"{name} is required.");
        if (bool.TryParse(text, out bool value))
            return value;
        if (text == "1") return true;
        if (text == "0") return false;
        throw AlpacaException.InvalidValue($"{name} is not a boolean.");
    }

    private static int ParseInt(IReadOnlyDictionary<string, string> values, string name)
    {
        if (!values.TryGetValue(name, out string? text) || !int.TryParse(text, out int value))
            throw AlpacaException.InvalidValue($"{name} is not an integer.");
        return value;
    }

    private static double ParseDouble(IReadOnlyDictionary<string, string> values, string name)
    {
        if (!values.TryGetValue(name, out string? text) ||
            !double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value))
            throw AlpacaException.InvalidValue($"{name} is not a number.");
        return value;
    }
}
