using System.Globalization;
using Qhy5t.Usb;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (!Environment.Is64BitProcess)
        {
            Console.Error.WriteLine("This probe must run as a 64-bit process.");
            return 2;
        }

        var root = FindRoot();
        var firmware = args.Length > 0 ? args[0] : FindFirmware(root);
        var outputDir = Path.Combine(root, "captures");
        Directory.CreateDirectory(outputDir);

        Console.WriteLine("QHY5T 64-bit capture-mode probe");
        Console.WriteLine($"Firmware file: {firmware}");

        try
        {
            using var camera = new Qhy5tCamera(firmware);
            camera.Open();
            Console.WriteLine($"Opened camera. Firmware uploaded this session: {camera.FirmwareWasUploaded}");
            Console.WriteLine($"Firmware version: 0x{camera.FirmwareVersion:X8}");

            var results = new List<ModeResult>
            {
                Capture(camera, outputDir, "full-g08-e200", 200, 0, 0, 2048, 1536, 1, 0x0008),
                Capture(camera, outputDir, "full-g60-e200", 200, 0, 0, 2048, 1536, 1, 0x0060),
                Capture(camera, outputDir, "full-g08-e50", 50, 0, 0, 2048, 1536, 1, 0x0008),
                Capture(camera, outputDir, "full-g08-e400", 400, 0, 0, 2048, 1536, 1, 0x0008),
                Capture(camera, outputDir, "roi-640x480", 200, 704, 528, 640, 480, 1, 0x0008),
                Capture(camera, outputDir, "bin2-full", 200, 0, 0, 2048, 1536, 2, 0x0008),
                Capture(camera, outputDir, "full-after-bin2", 200, 0, 0, 2048, 1536, 1, 0x0008)
            };

            Console.WriteLine();
            Console.WriteLine("Mode results:");
            foreach (var result in results)
            {
                Console.WriteLine(
                    $"{result.Name}: {result.Width}x{result.Height}, stride {result.Stride}, usb {result.FrameBytes}, " +
                    $"min {result.Min}, max {result.Max}, mean {result.Mean.ToString("F2", CultureInfo.InvariantCulture)}, " +
                    $"nonzero {result.Nonzero}/{result.Pixels}");
            }

            var failed = results.Where(r => r.Pixels == 0 || r.Nonzero == 0 || r.Max == r.Min).ToList();
            if (failed.Count > 0)
            {
                Console.Error.WriteLine("One or more captures had no usable pixel variation.");
                return 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            if (ex.InnerException != null)
                Console.Error.WriteLine("Inner: " + ex.InnerException.Message);
            return 1;
        }
    }

    private static ModeResult Capture(
        Qhy5tCamera camera,
        string outputDir,
        string name,
        int exposureMs,
        int x,
        int y,
        int width,
        int height,
        int binning,
        ushort gain)
    {
        camera.Program(exposureMs, x, y, width, height, gain, gain, gain, gain, binning);
        var image = camera.CaptureImage();
        var path = Path.Combine(outputDir, name + ".pgm");
        WritePgm(path, image, camera.Width, camera.Height);
        Console.WriteLine($"Saved {path} ({camera.Width}x{camera.Height})");
        return new ModeResult(
            name,
            camera.Width,
            camera.Height,
            camera.LineStride,
            camera.FrameBytes,
            image.Min(),
            image.Max(),
            image.Average(b => (double)b),
            image.Count(b => b != 0),
            image.Length);
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Qhy5t.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static string FindFirmware(string root)
    {
        for (DirectoryInfo? directory = new DirectoryInfo(root); directory != null; directory = directory.Parent)
        {
            foreach (var relative in new[]
            {
                Path.Combine("firmware", "qhy5t.hex"),
                Path.Combine("qhy5tviewer-master", "etc", "qhyccd", "qhy5t.hex")
            })
            {
                var candidate = Path.Combine(directory.FullName, relative);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        throw new FileNotFoundException("qhy5t.hex was not found. Pass the path to your local QHY5T firmware file.");
    }

    private static void WritePgm(string path, byte[] image, int width, int height)
    {
        using var stream = File.Create(path);
        using var writer = new StreamWriter(stream, leaveOpen: true);
        writer.Write($"P5\n{width} {height}\n255\n");
        writer.Flush();
        stream.Write(image, 0, image.Length);
    }

    private sealed record ModeResult(
        string Name,
        int Width,
        int Height,
        int Stride,
        int FrameBytes,
        byte Min,
        byte Max,
        double Mean,
        int Nonzero,
        int Pixels);
}
