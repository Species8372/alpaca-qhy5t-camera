namespace Qhy5t.Usb;

internal readonly record struct FirmwareRecord(ushort Address, byte[] Data);

internal static class IntelHex
{
    public static IReadOnlyList<FirmwareRecord> Load(string path)
    {
        var records = new List<FirmwareRecord>();
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (!line.StartsWith(':'))
                throw new InvalidDataException("Firmware line is not Intel HEX.");

            var bytes = Convert.FromHexString(line[1..]);
            if (bytes.Length < 5)
                throw new InvalidDataException("Firmware record is truncated.");

            var length = bytes[0];
            if (bytes.Length != length + 5)
                throw new InvalidDataException("Firmware record length mismatch.");

            byte checksum = 0;
            foreach (var b in bytes)
                checksum += b;
            if (checksum != 0)
                throw new InvalidDataException("Firmware record checksum failed.");

            var type = bytes[3];
            if (type == 0x01)
                break;
            if (type != 0x00)
                throw new InvalidDataException($"Unsupported firmware record type {type}.");

            var address = (ushort)((bytes[1] << 8) | bytes[2]);
            var payload = bytes.AsSpan(4, length).ToArray();
            records.Add(new FirmwareRecord(address, payload));
        }

        if (records.Count == 0)
            throw new InvalidDataException("Firmware file contains no data records.");
        return records;
    }
}
