using Qhy5t.Alpaca.Server;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null);

int port = int.TryParse(Arg(args, "--port"), out int parsed) ? parsed : 32324;
int discoveryPort = int.TryParse(Arg(args, "--discovery-port"), out int parsedDiscovery) ? parsedDiscovery : 32227;
bool discovery = !args.Contains("--no-discovery", StringComparer.OrdinalIgnoreCase);
string firmware = Arg(args, "--firmware") ?? FindFirmware();
string uniqueId = LoadUniqueId();
HashSet<string> cameraCommands = new(StringComparer.Ordinal)
{
    "action", "commandblind", "commandbool", "commandstring",
    "connect", "connected", "connecting", "description", "devicestate", "disconnect",
    "driverinfo", "driverversion", "interfaceversion", "name", "supportedactions",
    "abortexposure", "bayeroffsetx", "bayeroffsety", "binx", "biny", "camerastate",
    "cameraxsize", "cameraysize", "canabortexposure", "canasymmetricbin", "canfastreadout",
    "cangetcoolerpower", "canpulseguide", "cansetccdtemperature", "canstopexposure",
    "ccdtemperature", "cooleron", "coolerpower", "electronsperadu", "exposuremax",
    "exposuremin", "exposureresolution", "fastreadout", "fullwellcapacity", "gain",
    "gainmax", "gainmin", "gains", "hasshutter", "heatsinktemperature", "imagearray",
    "imagearrayvariant", "imageready", "ispulseguiding", "lastexposureduration",
    "lastexposurestarttime", "maxadu", "maxbinx", "maxbiny", "numx", "numy", "offset",
    "offsetmax", "offsetmin", "offsets", "percentcompleted", "pixelsizex", "pixelsizey",
    "pulseguide", "readoutmode", "readoutmodes", "sensorname", "sensortype",
    "setccdtemperature", "startexposure", "startx", "starty", "stopexposure",
    "subexposureduration"
};

builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Services.AddSingleton(new AlpacaCamera(firmware));
if (discovery)
    builder.Services.AddHostedService(_ => new DiscoveryService(port, discoveryPort));

var app = builder.Build();
var camera = app.Services.GetRequiredService<AlpacaCamera>();
try
{
    camera.HoldUsb();
    Console.WriteLine("QHY5T USB device held open.");
}
catch (Exception ex)
{
    Console.WriteLine("QHY5T USB hold failed: " + ex.Message);
}
int serverTransaction = 0;

app.MapGet("/", () => Results.Content(
    $"""
    <html><body>
    <h1>QHY5T Alpaca</h1>
    <p>Camera API: <a href="/api/v1/camera/0/connected">/api/v1/camera/0/connected</a></p>
    <p>Configured devices: <a href="/management/v1/configureddevices">/management/v1/configureddevices</a></p>
    <p>Discovery: {(discovery ? $"UDP {discoveryPort}" : "disabled")}</p>
    </body></html>
    """,
    "text/html"));

app.MapGet("/management/apiversions", (HttpRequest request) => Json(request, new[] { 1 }));
app.MapGet("/management/v1/description", (HttpRequest request) =>
    Json(request, new
    {
        ServerName = "QHY5T Alpaca",
        Manufacturer = "Local QHY5T driver",
        ManufacturerVersion = "0.1.0",
        Location = "local"
    }));
app.MapGet("/management/v1/configureddevices", (HttpRequest request) =>
    Json(request, new[]
    {
        new { DeviceName = "QHY5T", DeviceType = "Camera", DeviceNumber = 0, UniqueID = uniqueId }
    }));

app.MapMethods("/api/v1/camera/{device:int}/{member}", ["GET", "PUT"], async (HttpContext context, int device, string member) =>
{
    if (device != 0) return Results.Text("Camera device does not exist.", statusCode: 400);
    string path = context.Request.Path.Value ?? "";
    if (!string.Equals(path, $"/api/v1/camera/{device}/{member}", StringComparison.Ordinal) ||
        !string.Equals(member, member.ToLowerInvariant(), StringComparison.Ordinal) ||
        !cameraCommands.Contains(member))
        return Results.Text("Unsupported Alpaca path.", statusCode: 400);
    var form = HttpMethods.IsPut(context.Request.Method) ? await ReadForm(context.Request) : null;
    if (form != null && HasIncorrectPutCasing(form, member))
        return Results.Text("PUT parameter names must use the casing defined by the Alpaca API.", statusCode: 400);
    uint clientTransaction = Transaction(context.Request, form);
    uint server = (uint)Interlocked.Increment(ref serverTransaction);
    bool imageBytes = member == "imagearray" &&
        context.Request.Headers.Accept.Any(value => value?.Contains("application/imagebytes", StringComparison.OrdinalIgnoreCase) == true);

    try
    {
        if (imageBytes)
        {
            var payload = ImageBytes.Success(clientTransaction, server, camera.RequireImage());
            return Results.Bytes(payload, "application/imagebytes");
        }

        object? value = null;
        if (form == null)
            value = camera.Get(member);
        else if (IsMethod(member))
            camera.Invoke(member, form);
        else
            camera.Put(member, form);

        if (member is "imagearray" or "imagearrayvariant")
        {
            return Results.Json(new
            {
                Value = value,
                Type = 2,
                Rank = 2,
                ClientTransactionID = clientTransaction,
                ServerTransactionID = server,
                ErrorNumber = 0,
                ErrorMessage = ""
            });
        }

        return Results.Json(new
        {
            Value = value,
            ClientTransactionID = clientTransaction,
            ServerTransactionID = server,
            ErrorNumber = 0,
            ErrorMessage = ""
        });
    }
    catch (AlpacaException error)
    {
        if (imageBytes)
            return Results.Bytes(ImageBytes.Failure(clientTransaction, server, error.Number, error.Message), "application/imagebytes");
        return Results.Json(new
        {
            ClientTransactionID = clientTransaction,
            ServerTransactionID = server,
            ErrorNumber = error.Number,
            ErrorMessage = error.Message
        });
    }
    catch (Exception error)
    {
        if (imageBytes)
            return Results.Bytes(ImageBytes.Failure(clientTransaction, server, 0x500, error.Message), "application/imagebytes");
        return Results.Json(new
        {
            ClientTransactionID = clientTransaction,
            ServerTransactionID = server,
            ErrorNumber = 0x500,
            ErrorMessage = error.Message
        });
    }
});

app.MapGet("/setup", () => Results.Content(SetupPage(), "text/html"));
app.MapGet("/setup/v1/camera/0/setup", () => Results.Content(SetupPage(), "text/html"));
app.MapFallback(() => Results.Text("Unsupported Alpaca path.", statusCode: 400));
app.Lifetime.ApplicationStopping.Register(camera.Dispose);
app.Run();

static IResult Json(HttpRequest request, object value) => Results.Json(new
{
    Value = value,
    ClientTransactionID = Transaction(request),
    ServerTransactionID = 1u,
    ErrorNumber = 0,
    ErrorMessage = ""
});

static bool IsMethod(string member) =>
    member is "connect" or "disconnect" or "startexposure" or "abortexposure" or "stopexposure" or "pulseguide";

static async Task<Dictionary<string, string>> ReadForm(HttpRequest request)
{
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var pair in request.Query)
        values[pair.Key] = pair.Value.ToString();
    if (request.HasFormContentType)
    {
        var form = await request.ReadFormAsync();
        foreach (var pair in form)
            values[pair.Key] = pair.Value.ToString();
    }
    return values;
}

static bool HasIncorrectPutCasing(IReadOnlyDictionary<string, string> form, string member)
{
    string[] required = member switch
    {
        "connected" => ["Connected"],
        "binx" => ["BinX"],
        "biny" => ["BinY"],
        "startx" => ["StartX"],
        "starty" => ["StartY"],
        "numx" => ["NumX"],
        "numy" => ["NumY"],
        "gain" => ["Gain"],
        "startexposure" => ["Duration", "Light"],
        "pulseguide" => ["Direction", "Duration"],
        _ => []
    };
    foreach (string name in required)
    {
        if (form.ContainsKey(name))
            continue;
        if (form.Keys.Any(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return true;
    }
    return false;
}

static uint Transaction(HttpRequest request, IReadOnlyDictionary<string, string>? form = null)
{
    if (form != null)
    {
        foreach (var pair in form)
        {
            if (pair.Key.Equals("ClientTransactionID", StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(pair.Value, out uint fromBody))
                return fromBody;
        }
    }
    return uint.TryParse(request.Query["ClientTransactionID"], out uint value) ? value : 0;
}

static string SetupPage() =>
    """
    <html><body>
    <h1>QHY5T Alpaca</h1>
    <p>This camera is served locally on port 32324. Discovery uses UDP 32227.</p>
    <p>No extra setup values are required. Connect from the client after this server is running.</p>
    <p><a href="/">Server status</a></p>
    </body></html>
    """;

static string? Arg(string[] args, string name)
{
    int index = Array.FindIndex(args, value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static string FindFirmware()
{
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        foreach (var directory in new DirectoryInfo(start).AncestorsAndSelf())
        {
            foreach (var relative in new[]
            {
                Path.Combine("firmware", "qhy5t.hex"),
                Path.Combine("qhy5tviewer-master", "etc", "qhyccd", "qhy5t.hex")
            })
            {
                string candidate = Path.Combine(directory.FullName, relative);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
    }
    throw new FileNotFoundException("qhy5t.hex was not found. Run start-alpaca.ps1 to generate it from the installed QHY5T driver, or pass --firmware with the path to a local firmware file.");
}

static string LoadUniqueId()
{
    string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qhy5tAlpaca");
    Directory.CreateDirectory(directory);
    string path = Path.Combine(directory, "camera-0.id");
    if (File.Exists(path)) return File.ReadAllText(path).Trim();
    string id = Guid.NewGuid().ToString("N");
    File.WriteAllText(path, id);
    return id;
}

internal static class DirectoryInfoExtensions
{
    public static IEnumerable<DirectoryInfo> AncestorsAndSelf(this DirectoryInfo directory)
    {
        for (DirectoryInfo? current = directory; current != null; current = current.Parent)
            yield return current;
    }
}

public partial class Program;
