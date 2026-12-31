using System.Buffers.Binary;

namespace Qhy5t.Alpaca.Server;

internal static class ImageBytes
{
    internal const int HeaderBytes = 44;
    internal const int UInt16 = 8;
    internal const int Int32 = 2;

    internal static byte[] Success(uint clientTransaction, uint serverTransaction, int[,] image)
    {
        int width = image.GetLength(0), height = image.GetLength(1);
        var payload = new byte[HeaderBytes + checked(width * height * 2)];
        WriteHeader(payload, 0, clientTransaction, serverTransaction, Int32, UInt16, 2, width, height);
        int offset = HeaderBytes;
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(offset, 2), checked((ushort)image[x, y]));
                offset += 2;
            }
        }
        return payload;
    }

    internal static byte[] Failure(uint clientTransaction, uint serverTransaction, int errorNumber, string message)
    {
        var text = System.Text.Encoding.UTF8.GetBytes(message);
        var payload = new byte[HeaderBytes + text.Length];
        WriteHeader(payload, errorNumber, clientTransaction, serverTransaction, 0, 0, 0, 0, 0);
        text.CopyTo(payload, HeaderBytes);
        return payload;
    }

    private static void WriteHeader(byte[] payload, int errorNumber, uint clientTransaction, uint serverTransaction,
        int imageType, int transmissionType, int rank, int dimension1, int dimension2)
    {
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4, 4), errorNumber);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8, 4), clientTransaction);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12, 4), serverTransaction);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(16, 4), HeaderBytes);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(20, 4), imageType);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(24, 4), transmissionType);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(28, 4), rank);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(32, 4), dimension1);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(36, 4), dimension2);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(40, 4), 0);
    }
}
