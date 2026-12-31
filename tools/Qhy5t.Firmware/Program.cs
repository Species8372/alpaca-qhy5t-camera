using System.Globalization;
using System.Text;

const int RecordStride = 0x16;
const int ExpectedRecords = 304;
const int ExpectedBytes = 4302;

string? dllPath = Arg(args, "--dll");
string? outputPath = Arg(args, "--out");

dllPath ??= FindInstalledDll();
if (dllPath == null || !File.Exists(dllPath))
{
    Console.Error.WriteLine("QHY5TDLL.dll was not found. Install the QHY5T WinUSB driver, or pass --dll with the path to that file.");
    return 2;
}

outputPath ??= Path.Combine(FindRepoRoot(), "firmware", "qhy5t.hex");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);

byte[] dll = File.ReadAllBytes(dllPath);
var records = ReadFirmwareTable(dll);
if (records.Count != ExpectedRecords || records.Sum(record => record.Data.Length) != ExpectedBytes)
{
    Console.Error.WriteLine($"Unexpected firmware table in {dllPath}: {records.Count} records, {records.Sum(record => record.Data.Length)} bytes.");
    return 3;
}

File.WriteAllText(outputPath, WriteIntelHex(records), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
Console.WriteLine($"Wrote {records.Count} records, {ExpectedBytes} bytes to {Path.GetFullPath(outputPath)}");
Console.WriteLine($"Source: {Path.GetFullPath(dllPath)}");
return 0;

static string? Arg(string[] args, string name)
{
    int index = Array.FindIndex(args, value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static string? FindInstalledDll()
{
    string systemX86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
    string candidate = Path.Combine(systemX86, "QHY5TDLL.dll");
    return File.Exists(candidate) ? candidate : null;
}

static string FindRepoRoot()
{
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        for (DirectoryInfo? directory = new DirectoryInfo(start); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Qhy5t.sln")))
                return directory.FullName;
        }
    }
    return Directory.GetCurrentDirectory();
}

static List<(ushort Address, byte[] Data)> ReadFirmwareTable(byte[] dll)
{
    var matches = new List<List<(ushort Address, byte[] Data)>>();
    for (int offset = 0; offset + RecordStride <= dll.Length; offset++)
    {
        if (!TryReadTable(dll, offset, out var records))
            continue;
        matches.Add(records);
        offset += records.Count * RecordStride;
    }

    if (matches.Count != 1)
        throw new InvalidDataException($"Expected one QHY5T firmware table, found {matches.Count}.");
    return matches[0];
}

static bool TryReadTable(byte[] dll, int offset, out List<(ushort Address, byte[] Data)> records)
{
    records = [];
    int position = offset;
    int total = 0;
    while (position + RecordStride <= dll.Length)
    {
        byte length = dll[position];
        byte reserved = dll[position + 1];
        ushort address = (ushort)(dll[position + 2] | (dll[position + 3] << 8));
        byte flag = dll[position + 4];
        if (flag != 0)
            break;
        if (reserved != 0 || length is < 1 or > 16)
            return false;
        if (position + 5 + length > dll.Length)
            return false;

        records.Add((address, dll.AsSpan(position + 5, length).ToArray()));
        total += length;
        position += RecordStride;
        if (records.Count > ExpectedRecords)
            return false;
    }

    return records.Count == ExpectedRecords && total == ExpectedBytes &&
           position + RecordStride <= dll.Length && dll[position + 4] != 0;
}

static string WriteIntelHex(IReadOnlyList<(ushort Address, byte[] Data)> records)
{
    var text = new StringBuilder();
    foreach (var record in records)
    {
        text.Append(':');
        AppendByte(text, (byte)record.Data.Length);
        AppendByte(text, (byte)(record.Address >> 8));
        AppendByte(text, (byte)(record.Address & 0xFF));
        AppendByte(text, 0);
        byte checksum = (byte)(record.Data.Length + (record.Address >> 8) + (record.Address & 0xFF));
        foreach (byte value in record.Data)
        {
            AppendByte(text, value);
            checksum += value;
        }
        AppendByte(text, (byte)(0 - checksum));
        text.Append('\n');
    }
    text.Append(":00000001FF\n");
    return text.ToString();
}

static void AppendByte(StringBuilder text, byte value) =>
    text.Append(value.ToString("X2", CultureInfo.InvariantCulture));
