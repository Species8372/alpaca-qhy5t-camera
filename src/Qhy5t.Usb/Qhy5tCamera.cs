using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Qhy5t.Usb.WinUsbNative;

namespace Qhy5t.Usb;

public sealed class Qhy5tCamera : IDisposable
{
    public static readonly Guid InterfaceGuid = new("8BD68E8B-CB73-49DF-98B8-DB58AA4ED805");
    public const ushort VendorId = 0x1618;
    public const ushort ProductId = 0x0910;
    public const uint ExpectedFirmwareVersion = 0x01328F52;
    public const int SensorWidth = 2048;
    public const int SensorHeight = 1536;
    public const byte BulkInPipe = 0x82;
    public const byte BulkOutPipe = 0x01;

    private readonly string _firmwarePath;
    private SafeFileHandle? _file;
    private IntPtr _winUsb = IntPtr.Zero;
    private bool _disposed;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int LineStride { get; private set; }
    public int FrameBytes { get; private set; }
    public uint FirmwareVersion { get; private set; }
    public bool FirmwareWasUploaded { get; private set; }
    public byte[] LastProgramPacket { get; private set; } = Array.Empty<byte>();
    private bool _streamValid;
    private readonly object _frameGate = new();
    private Thread? _reader;
    private volatile bool _readerStop;
    private byte[]? _latestImage;
    private int _publishedFrames;
    private Exception? _readerError;
    private bool _settleUntilNonEmpty;
    private int _emptySettleFrames;

    public Qhy5tCamera(string firmwarePath)
    {
        _firmwarePath = firmwarePath;
    }

    public void Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CloseUsb();

        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                OpenOnce();
                var descriptor = ReadDeviceDescriptor();
                FirmwareWasUploaded = descriptor[16] == 0;
                if (!FirmwareWasUploaded)
                {
                    FirmwareVersion = ReadFirmwareVersion();
                    if (FirmwareVersion != ExpectedFirmwareVersion)
                    {
                        throw new InvalidOperationException(
                            $"Unexpected firmware version 0x{FirmwareVersion:X8}, expected 0x{ExpectedFirmwareVersion:X8}.");
                    }
                    ConfigurePipes();
                    ResyncInput();
                    return;
                }

                UploadFirmware();
                CloseUsb();
                Thread.Sleep(5000);
            }
            catch (Exception ex)
            {
                last = ex;
                CloseUsb();
                Thread.Sleep(500);
            }
        }

        var detail = last?.InnerException?.Message ?? last?.Message;
        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(detail)
                ? "Could not open the QHY5T after firmware handling."
                : $"Could not open the QHY5T after firmware handling. {detail}",
            last);
    }

    public void ProgramFullFrame(int exposureMs, ushort gainRegister)
    {
        Program(exposureMs, 0, 0, SensorWidth, SensorHeight, gainRegister, gainRegister, gainRegister, gainRegister);
    }

    public void Program(
        int exposureMs,
        int x,
        int y,
        int width,
        int height,
        ushort gg1,
        ushort gb,
        ushort gr,
        ushort gg2,
        int binning = 1,
        int vblank = 25,
        int hblank = 142)
    {
        EnsureOpen();
        if (binning is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(binning), "Binning must be 1 or 2.");
        if (exposureMs > 60000)
            exposureMs = 60000;
        if (width < 2 || height < 2)
            throw new ArgumentOutOfRangeException("Width and height must be at least 2.");
        if (x + width > SensorWidth || y + height > SensorHeight)
            throw new ArgumentOutOfRangeException("ROI exceeds 2048x1536.");

        var frameWidth = width;
        var frameHeight = height;

        int packetWidth = width - 1;
        int packetHeight = height - 1;
        int packetX = x;
        int packetY = y;
        int preblank;
        int reg22;
        int reg23;
        var vbAdjust = vblank - 0x19;
        int reset;
        int sensorFrame;
        int totalHeight;
        int lineStride;

        if (binning == 1)
        {
            packetX &= ~1;
            packetWidth = (packetWidth & ~1) + 1;
            packetHeight = (packetHeight & ~1) + 1;
            packetX += 0x20;
            packetY += 0x14;
            preblank = 0x171;
            reg22 = 0;
            reg23 = 0;
            lineStride = packetWidth + hblank + 3 + preblank;
            totalHeight = packetHeight + vblank + 2;
            sensorFrame = lineStride * totalHeight;
            reset = (0x602 - (vbAdjust * 2) - (packetHeight + 1)) * lineStride
                + (0x800 - (packetWidth + 1)) * (totalHeight - vbAdjust + 10)
                + (0x800 - (packetWidth + 1)) * (0x600 - (packetHeight + 1));
        }
        else
        {
            if (packetWidth < 0x3B0)
                packetWidth = 0x3B0;
            packetX &= ~3;
            packetWidth = (packetWidth & ~3) + 3;
            packetHeight = (packetHeight & ~3) + 3;
            frameWidth = width / 2;
            frameHeight = height / 2;
            packetX += 0x20;
            packetY += 0x14;
            preblank = 0x2B7;
            reg22 = 0x11;
            reg23 = 0x11;
            lineStride = ((packetWidth + 1) >> 1) + hblank + 4 + preblank;
            totalHeight = frameHeight + vblank + 2;
            sensorFrame = lineStride * totalHeight;
            reset = unchecked((int)0xFFFFFF16 - (vbAdjust * 4)) * lineStride
                + (lineStride * 3) * (0x300 - frameHeight)
                - 1
                + (0x400 - ((packetWidth + 1) >> 1)) * 0x86F;
        }

        ushort shutter;
        var remainingExposure = exposureMs;
        if (sensorFrame / 24000 < exposureMs)
        {
            shutter = (ushort)(totalHeight - 1);
            remainingExposure = exposureMs - (sensorFrame / 24000);
        }
        else
        {
            var computed = (exposureMs * 24000) / lineStride;
            shutter = (ushort)Math.Max(1, computed);
            reset += (shutter + (binning == 1 ? 1 : 4)) * lineStride;
            if (binning == 2)
                sensorFrame -= lineStride;
            remainingExposure = 0;
        }

        if (binning == 1)
        {
            reset %= sensorFrame;
            reset += 0x3CFDE6 - preblank - 0x148 + sensorFrame;
        }
        else
        {
            reset += 0x3CFDE6 - preblank - 0x13C + sensorFrame;
        }

        var pre = vblank * lineStride;
        var frameBytes = lineStride * frameHeight;
        if ((frameBytes % 0x200) != 0)
            frameBytes += 0x200 - (frameBytes % 0x200);
        var post = sensorFrame - pre - frameBytes;

        var packet = new byte[64];
        var i = 0;
        packet[i++] = (byte)(remainingExposure & 0xFF);
        packet[i++] = (byte)((remainingExposure >> 8) & 0xFF);
        WriteBe16(packet, ref i, gg1);
        WriteBe16(packet, ref i, gb);
        WriteBe16(packet, ref i, gr);
        WriteBe16(packet, ref i, gg2);
        WriteBe16(packet, ref i, (ushort)packetY);
        WriteBe16(packet, ref i, (ushort)packetX);
        WriteBe16(packet, ref i, (ushort)packetHeight);
        WriteBe16(packet, ref i, (ushort)packetWidth);
        WriteBe16(packet, ref i, (ushort)hblank);
        WriteBe16(packet, ref i, (ushort)vblank);
        WriteBe16(packet, ref i, (ushort)reg22);
        WriteBe16(packet, ref i, (ushort)reg23);
        packet[i++] = (byte)((shutter >> 24) & 0xFF);
        packet[i++] = (byte)((shutter >> 16) & 0xFF);
        packet[i++] = (byte)((shutter >> 8) & 0xFF);
        packet[i++] = (byte)(shutter & 0xFF);
        WriteBe16(packet, ref i, 3);
        packet[i++] = 0x5F;
        packet[i++] = 0;
        packet[i++] = 0;
        WriteLe24(packet, ref i, pre);
        WriteLe24(packet, ref i, frameBytes);
        WriteLe24(packet, ref i, post);
        WriteLe24(packet, ref i, reset);
        // The camera keeps producing frames after one program packet.
        // Reprogram only when exposure, gain, ROI, or binning changes.
        if (_streamValid && LastProgramPacket.AsSpan().SequenceEqual(packet))
        {
            EnsureReader();
            return;
        }

        // Stop the reader before changing frame size. Aborting a read mid-frame
        // leaves the bulk pipe out of sync, which shows up as a vertical black band.
        StopReader();
        CancelStream();
        Thread.Sleep(50);
        ResyncInput();
        RestartRunningFirmware();
        Width = frameWidth;
        Height = frameHeight;
        LineStride = lineStride;
        FrameBytes = frameBytes;
        ControlOut(0x11, 0, 0, packet);
        LastProgramPacket = packet;
        _streamValid = true;
        SetPipeTimeout(BulkInPipe, (uint)Math.Max(remainingExposure + 1000, 2000));
        // Start reading immediately so the new stream cannot overflow while the sensor settles.
        StartReader(settleUntilNonEmpty: true);
    }

    public byte[] ReadRawFrame(int timeoutRetries = 20)
    {
        EnsureOpen();
        var frameBytes = FrameBytes;
        var raw = new byte[frameBytes];
        uint transferred = 0;
        for (var attempt = 0; attempt < timeoutRetries; attempt++)
        {
            if (!WinUsb_ReadPipe(_winUsb, BulkInPipe, raw, (uint)raw.Length, out transferred, IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                if (_readerStop)
                    throw new Win32Exception(error, "Frame read stopped.");
                _streamValid = false;
                if (attempt == timeoutRetries - 1)
                    throw new Win32Exception(error, $"WinUsb_ReadPipe failed after {attempt + 1} attempts.");
                continue;
            }
            if (transferred == (uint)frameBytes)
                return raw;
        }

        throw new InvalidOperationException(
            $"Frame read ended with {transferred} bytes, expected {frameBytes}.");
    }

    public byte[] CaptureImage(int maxSettleFrames = 80)
    {
        _ = maxSettleFrames;
        // The reader keeps the bulk IN pipe drained so unread frames cannot stall USB.
        // After a program packet the first buffers are often empty.
        // On this camera, 256x192 needed 23 empty frames before a real image.
        EnsureOpen();
        if (!_streamValid)
            throw new InvalidOperationException("Camera has not been programmed.");
        EnsureReader();

        var deadline = DateTime.UtcNow.AddSeconds(60);
        lock (_frameGate)
        {
            var target = _publishedFrames + 1;
            while (_publishedFrames < target)
            {
                if (_readerError != null)
                    throw new InvalidOperationException(_readerError.Message, _readerError);
                if (_readerStop)
                    throw new OperationCanceledException("Frame capture was stopped.");
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException($"Timed out waiting for a {Width}x{Height} frame.");
                Monitor.Wait(_frameGate, 100);
            }

            if (_latestImage == null)
                throw new InvalidOperationException("Camera frame was not available.");
            var image = new byte[_latestImage.Length];
            Buffer.BlockCopy(_latestImage, 0, image, 0, image.Length);
            return image;
        }
    }

    private void StartReader(bool settleUntilNonEmpty)
    {
        StopReader();
        lock (_frameGate)
        {
            _readerStop = false;
            _readerError = null;
            _latestImage = null;
            _settleUntilNonEmpty = settleUntilNonEmpty;
            _emptySettleFrames = 0;
        }
        _reader = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = "QHY5T frame reader"
        };
        _reader.Start();
    }

    private void EnsureReader()
    {
        if (_reader is { IsAlive: true })
            return;
        if (!_streamValid)
            return;
        StartReader(settleUntilNonEmpty: false);
    }

    private void StopReader()
    {
        var reader = _reader;
        if (reader == null)
            return;

        _readerStop = true;
        if (_winUsb != IntPtr.Zero)
            WinUsb_AbortPipe(_winUsb, BulkInPipe);
        if (!reader.Join(3000))
            throw new TimeoutException("Timed out stopping the QHY5T frame reader.");
        _reader = null;
        lock (_frameGate)
            Monitor.PulseAll(_frameGate);
    }

    private void ReadLoop()
    {
        const int maxSettleFrames = 80;
        try
        {
            while (!_readerStop)
            {
                var raw = ReadRawFrame();
                if (_readerStop)
                    return;

                if (_settleUntilNonEmpty && IsEmpty(raw))
                {
                    _emptySettleFrames++;
                    if (_emptySettleFrames >= maxSettleFrames)
                    {
                        _streamValid = false;
                        throw new InvalidOperationException(
                            $"Camera returned only empty frames after programming {Width}x{Height}.");
                    }
                    continue;
                }

                _settleUntilNonEmpty = false;
                var image = CropFrame(raw);
                lock (_frameGate)
                {
                    _latestImage = image;
                    _publishedFrames++;
                    Monitor.PulseAll(_frameGate);
                }
            }
        }
        catch (Exception ex)
        {
            if (_readerStop)
                return;
            _streamValid = false;
            lock (_frameGate)
            {
                _readerError = ex;
                Monitor.PulseAll(_frameGate);
            }
        }
    }

    private static bool IsEmpty(byte[] raw)
    {
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != 0)
                return false;
        }
        return true;
    }

    public byte[] CropFrame(byte[] raw)
    {
        var image = new byte[Width * Height];
        for (var row = 0; row < Height; row++)
            Buffer.BlockCopy(raw, row * LineStride, image, row * Width, Width);
        return image;
    }

    public bool IsResponsive()
    {
        if (_winUsb == IntPtr.Zero)
            return false;
        try
        {
            ReadDeviceDescriptor();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void PulseGuide(ushort directionCommand, int durationMs)
    {
        EnsureOpen();
        if (durationMs < 0)
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Guide duration must be zero or greater.");
        // QGVideo passes milliseconds to GuideCommand. The vendor DLL multiplies that
        // value by 10 before sending both axis times as 32-bit values.
        var firmwareTicks = checked(durationMs * 10);
        var payload = new byte[8];
        BitConverter.TryWriteBytes(payload.AsSpan(0, 4), firmwareTicks);
        BitConverter.TryWriteBytes(payload.AsSpan(4, 4), firmwareTicks);
        ControlOut(0x10, 0, directionCommand, payload);
    }

    public void CancelExposure()
    {
        if (_winUsb == IntPtr.Zero)
            return;
        try
        {
            StopReader();
            CancelStream();
            ResyncInput();
        }
        catch
        {
            CloseUsb();
        }
        _streamValid = false;
    }

    private void RestartRunningFirmware()
    {
        // Hold the FX2 CPU in reset, then start the already loaded firmware again.
        ControlOut(0xA0, 0xE600, 0, new byte[] { 1 });
        Thread.Sleep(10);
        ControlOut(0xA0, 0xE600, 0, new byte[] { 0 });
        Thread.Sleep(50);
        var version = ReadFirmwareVersion();
        if (version != ExpectedFirmwareVersion)
        {
            throw new InvalidOperationException(
                $"Firmware restart returned 0x{version:X8}, expected 0x{ExpectedFirmwareVersion:X8}.");
        }
        ConfigurePipes();
    }

    private void CancelStream()
    {
        var payload = new byte[] { (byte)'0' };
        WinUsb_WritePipe(_winUsb, BulkOutPipe, payload, 1, out _, IntPtr.Zero);
    }

    private void ResyncInput()
    {
        if (_winUsb == IntPtr.Zero)
            return;

        WinUsb_AbortPipe(_winUsb, BulkInPipe);
        WinUsb_ResetPipe(_winUsb, BulkInPipe);
        SetPipeTimeout(BulkInPipe, 40);
        var discard = new byte[16 * 1024];
        for (var i = 0; i < 512; i++)
        {
            if (!WinUsb_ReadPipe(_winUsb, BulkInPipe, discard, (uint)discard.Length, out var transferred, IntPtr.Zero)
                || transferred == 0)
            {
                break;
            }
        }
        WinUsb_FlushPipe(_winUsb, BulkInPipe);
        WinUsb_ResetPipe(_winUsb, BulkInPipe);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        try
        {
            CancelExposure();
        }
        catch
        {
            // Closing should still release the handle.
        }
        try
        {
            StopReader();
        }
        catch
        {
            // Closing should still release the handle.
        }
        CloseUsb();
        _disposed = true;
    }

    private void OpenOnce()
    {
        var path = FindDevicePath()
            ?? throw new InvalidOperationException("No present QHY5T WinUSB interface was found.");

        _file = CreateFile(
            path,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileAttributeNormal | FileFlagOverlapped,
            IntPtr.Zero);
        if (_file.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, $"CreateFile failed for the QHY5T (Win32 {error}).");
        }

        if (!WinUsb_Initialize(_file, out _winUsb))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WinUsb_Initialize failed.");
    }

    private byte[] ReadDeviceDescriptor()
    {
        var descriptor = new byte[18];
        ControlIn(0x06, 0x0100, 0, descriptor, requestType: 0x80);
        if (descriptor[8] != (VendorId & 0xFF) || descriptor[9] != (VendorId >> 8)
            || descriptor[10] != (ProductId & 0xFF) || descriptor[11] != (ProductId >> 8))
        {
            throw new InvalidOperationException("Opened USB device is not VID 1618 PID 0910.");
        }
        return descriptor;
    }

    private uint ReadFirmwareVersion()
    {
        var buffer = new byte[4];
        ControlIn(0x55, 0, 0x63, buffer);
        return BitConverter.ToUInt32(buffer, 0);
    }

    private void UploadFirmware()
    {
        if (!File.Exists(_firmwarePath))
            throw new FileNotFoundException("QHY5T firmware HEX was not found.", _firmwarePath);

        // Cypress FX2 RAM loads use vendor request 0xA0 with the address in wValue.
        // CPUCS is 0xE600: write 1 to hold the 8051 in reset, write 0 to start it.
        ControlOut(0xA0, 0xE600, 0, new byte[] { 1 });
        Thread.Sleep(100);
        foreach (var record in IntelHex.Load(_firmwarePath))
            ControlOut(0xA0, record.Address, 0, record.Data);
        Thread.Sleep(100);
        ControlOut(0xA0, 0xE600, 0, new byte[] { 0 });
    }

    private void ConfigurePipes()
    {
        byte ignoreShort = 0;
        if (!WinUsb_SetPipePolicy(_winUsb, BulkInPipe, IgnoreShortPackets, 1, ref ignoreShort))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set IGNORE_SHORT_PACKETS.");

        byte autoClear = 1;
        if (!WinUsb_SetPipePolicy(_winUsb, BulkInPipe, AutoClearStall, 1, ref autoClear))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set AUTO_CLEAR_STALL on IN pipe.");
        if (!WinUsb_SetPipePolicy(_winUsb, BulkOutPipe, AutoClearStall, 1, ref autoClear))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set AUTO_CLEAR_STALL on OUT pipe.");
    }

    private void SetPipeTimeout(byte pipe, uint timeoutMs)
    {
        if (!WinUsb_SetPipePolicy(_winUsb, pipe, PipeTransferTimeout, 4, ref timeoutMs))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set pipe timeout.");
    }

    private void ControlOut(byte request, ushort value, ushort index, byte[] buffer)
    {
        var packet = new WinUsbSetupPacket
        {
            RequestType = 0x40,
            Request = request,
            Value = value,
            Index = index,
            Length = (ushort)buffer.Length
        };
        if (!WinUsb_ControlTransfer(_winUsb, packet, buffer, (uint)buffer.Length, out var transferred, IntPtr.Zero)
            || transferred != (uint)buffer.Length)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Vendor OUT 0x{request:X2} failed.");
        }
    }

    private void ControlIn(byte request, ushort value, ushort index, byte[] buffer, byte requestType = 0xC0)
    {
        var packet = new WinUsbSetupPacket
        {
            RequestType = requestType,
            Request = request,
            Value = value,
            Index = index,
            Length = (ushort)buffer.Length
        };
        if (!WinUsb_ControlTransfer(_winUsb, packet, buffer, (uint)buffer.Length, out var transferred, IntPtr.Zero)
            || transferred != (uint)buffer.Length)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Vendor IN 0x{request:X2} failed.");
        }
    }

    private void EnsureOpen()
    {
        if (_winUsb == IntPtr.Zero)
            throw new InvalidOperationException("Camera is not open.");
    }

    private void CloseUsb()
    {
        _streamValid = false;
        _readerStop = true;
        if (_winUsb != IntPtr.Zero)
        {
            WinUsb_Free(_winUsb);
            _winUsb = IntPtr.Zero;
        }
        _file?.Dispose();
        _file = null;
    }

    private static string? FindDevicePath()
    {
        var guid = InterfaceGuid;
        var info = SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (info == IntPtr.Zero || info == new IntPtr(-1))
            return null;

        try
        {
            for (uint index = 0; ; index++)
            {
                var iface = new SpDeviceInterfaceData { CbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(info, IntPtr.Zero, ref guid, index, ref iface))
                    break;

                SetupDiGetDeviceInterfaceDetail(info, ref iface, IntPtr.Zero, 0, out var needed, IntPtr.Zero);
                if (needed == 0)
                    continue;

                var detail = Marshal.AllocHGlobal((int)needed);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(info, ref iface, detail, needed, out _, IntPtr.Zero))
                        continue;
                    var path = Marshal.PtrToStringUni(detail + 4);
                    if (!string.IsNullOrWhiteSpace(path))
                        return path;
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(info);
        }

        return null;
    }

    private static void WriteBe16(byte[] packet, ref int index, ushort value)
    {
        packet[index++] = (byte)(value >> 8);
        packet[index++] = (byte)(value & 0xFF);
    }

    private static void WriteLe24(byte[] packet, ref int index, int value)
    {
        packet[index++] = (byte)(value & 0xFF);
        packet[index++] = (byte)((value >> 8) & 0xFF);
        packet[index++] = (byte)((value >> 16) & 0xFF);
    }
}
