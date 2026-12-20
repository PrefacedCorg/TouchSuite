using System.IO.MemoryMappedFiles;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TouchSuite.RawInput;

/// <summary>
/// 单生产者/单消费者共享内存环。
/// <para>父进程创建映射；高权限 RawInput helper 打开映射并发布 InputItem；
/// 父进程只读取。槽位写完后再发布序号，避免读到半帧。</para>
/// </summary>
public sealed unsafe class RawInputSharedRingBuffer : IDisposable
{
    private const long Magic = 0x314E495741524343; // "CCRAWIN1"
    private const int Version = 1;
    private const int HeaderSize = 4096;
    private const int SlotHeaderSize = 16;
    private const int MaxErrorBytes = 768;
    private const int MaxEncodedStringCacheEntries = 64;

    private const int OffsetVersion = 8;
    private const int OffsetHeaderSize = 12;
    private const int OffsetSlotCount = 16;
    private const int OffsetSlotCapacity = 20;
    private const int OffsetPublished = 24;
    private const int OffsetConsumed = 32;
    private const int OffsetDropped = 40;
    private const int OffsetReady = 48;
    private const int OffsetTouchDeviceCount = 52;
    private const int OffsetStopRequested = 56;
    private const int OffsetUseSystemPointer = 60;
    private const int OffsetHelperPid = 64;
    private const int OffsetHelperElevated = 68;
    private const int OffsetErrorLength = 72;
    private const int OffsetError = 76;

    public const int DefaultSlotCount = 512;
    public const int DefaultSlotCapacity = 4 * 1024;

    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly SafeMemoryMappedViewHandle _viewHandle;
    private readonly bool _canPublish;
    private readonly bool _canConsume;
    private readonly int _slotCount;
    private readonly int _slotMask;
    private readonly int _slotCapacity;
    private readonly int _slotStride;
    private readonly MemoryStream _scratch;
    private readonly BinaryWriter _writer;
    private readonly Dictionary<string, byte[]> _encodedStrings;
    private byte* _basePointer;
    private bool _hasPointer;
    private bool _disposed;

    private RawInputSharedRingBuffer(string name, bool create, bool canPublish, bool canConsume,
        int slotCount, int slotCapacity)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("共享内存名称不能为空", nameof(name));

        try
        {
            _mapping = create
                ? MemoryMappedFile.CreateNew(name, HeaderSize + (long)slotCount * (SlotHeaderSize + slotCapacity))
                : MemoryMappedFile.OpenExisting(name);
            _view = _mapping.CreateViewAccessor();
            _viewHandle = _view.SafeMemoryMappedViewHandle;

            byte* pointer = null;
            _viewHandle.AcquirePointer(ref pointer);
            _basePointer = pointer + _view.PointerOffset;
            _hasPointer = true;

            _canPublish = canPublish;
            _canConsume = canConsume;

            if (create)
            {
                _slotCount = ValidateSlotCount(slotCount);
                _slotCapacity = Math.Max(1024, slotCapacity);
                _slotMask = _slotCount - 1;
                _slotStride = SlotHeaderSize + _slotCapacity;
                Volatile.Write(ref ReadLong(0), Magic);
                Volatile.Write(ref ReadInt(OffsetVersion), Version);
                Volatile.Write(ref ReadInt(OffsetHeaderSize), HeaderSize);
                Volatile.Write(ref ReadInt(OffsetSlotCount), _slotCount);
                Volatile.Write(ref ReadInt(OffsetSlotCapacity), _slotCapacity);
                Volatile.Write(ref ReadInt(OffsetUseSystemPointer), 1);
            }
            else
            {
                if (Volatile.Read(ref ReadLong(0)) != Magic)
                    throw new InvalidDataException("RawInput 共享内存 magic 不匹配");
                if (Volatile.Read(ref ReadInt(OffsetVersion)) != Version)
                    throw new InvalidDataException("RawInput 共享内存版本不匹配");
                if (Volatile.Read(ref ReadInt(OffsetHeaderSize)) != HeaderSize)
                    throw new InvalidDataException("RawInput 共享内存头长度不匹配");

                _slotCount = ValidateSlotCount(Volatile.Read(ref ReadInt(OffsetSlotCount)));
                _slotCapacity = Math.Max(1024, Volatile.Read(ref ReadInt(OffsetSlotCapacity)));
                _slotMask = _slotCount - 1;
                _slotStride = SlotHeaderSize + _slotCapacity;
            }

            if (_canPublish)
            {
                _scratch = new MemoryStream(_slotCapacity);
                _writer = new BinaryWriter(_scratch, Encoding.UTF8, leaveOpen: true);
                _encodedStrings = new Dictionary<string, byte[]>(StringComparer.Ordinal)
                {
                    [""] = Array.Empty<byte>()
                };
            }
            else
            {
                _scratch = null!;
                _writer = null!;
                _encodedStrings = null!;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static RawInputSharedRingBuffer CreateHost(string name,
        int slotCount = DefaultSlotCount, int slotCapacity = DefaultSlotCapacity)
        => new(name, create: true, canPublish: false, canConsume: true, slotCount, slotCapacity);

    public static RawInputSharedRingBuffer OpenProducer(string name)
        => new(name, create: false, canPublish: true, canConsume: false,
            DefaultSlotCount, DefaultSlotCapacity);

    public bool IsReady => Volatile.Read(ref ReadInt(OffsetReady)) != 0;
    public int TouchDeviceCount => Volatile.Read(ref ReadInt(OffsetTouchDeviceCount));
    public long DroppedItems => Volatile.Read(ref ReadLong(OffsetDropped));
    public long PublishedSequence => Volatile.Read(ref ReadLong(OffsetPublished));

    public bool UseSystemPointerPosition
    {
        get => Volatile.Read(ref ReadInt(OffsetUseSystemPointer)) != 0;
        set => Volatile.Write(ref ReadInt(OffsetUseSystemPointer), value ? 1 : 0);
    }

    public bool StopRequested
    {
        get => Volatile.Read(ref ReadInt(OffsetStopRequested)) != 0;
        set => Volatile.Write(ref ReadInt(OffsetStopRequested), value ? 1 : 0);
    }

    public void MarkReady(int touchDeviceCount, int helperPid, bool helperElevated)
    {
        ThrowIfDisposed();
        if (!_canPublish)
            throw new InvalidOperationException("只有 producer 可以标记 ready");

        Volatile.Write(ref ReadInt(OffsetTouchDeviceCount), Math.Max(0, touchDeviceCount));
        Volatile.Write(ref ReadInt(OffsetHelperPid), helperPid);
        Volatile.Write(ref ReadInt(OffsetHelperElevated), helperElevated ? 1 : 0);
        Volatile.Write(ref ReadInt(OffsetReady), 1);
    }

    public bool IsHelperElevated => Volatile.Read(ref ReadInt(OffsetHelperElevated)) != 0;
    public int HelperPid => Volatile.Read(ref ReadInt(OffsetHelperPid));

    public bool TryPublish(InputItem item)
    {
        ThrowIfDisposed();
        if (!_canPublish)
            throw new InvalidOperationException("当前共享内存视图不可写入");

        long published = Volatile.Read(ref ReadLong(OffsetPublished));
        long consumed = Volatile.Read(ref ReadLong(OffsetConsumed));
        if (published - consumed >= _slotCount)
        {
            Interlocked.Increment(ref ReadLong(OffsetDropped));
            return false;
        }

        _scratch.Position = 0;
        _scratch.SetLength(0);
        WriteItem(item);
        _writer.Flush();

        int length = checked((int)_scratch.Length);
        if (length <= 0 || length > _slotCapacity)
        {
            Interlocked.Increment(ref ReadLong(OffsetDropped));
            return false;
        }

        byte* slot = GetSlotPointer(published);
        byte[] payload = _scratch.GetBuffer();
        fixed (byte* source = payload)
            Buffer.MemoryCopy(source, slot + SlotHeaderSize, _slotCapacity, length);
        Volatile.Write(ref *(int*)slot, length);
        Interlocked.Exchange(ref ReadLong(OffsetPublished), published + 1);
        return true;
    }

    public int Drain(List<InputItem> output, int maxItems = 4096)
    {
        ThrowIfDisposed();
        if (!_canConsume)
            throw new InvalidOperationException("当前共享内存视图不可读取");
        if (output == null)
            throw new ArgumentNullException(nameof(output));

        int count = 0;
        long consumed = Volatile.Read(ref ReadLong(OffsetConsumed));
        long published = Volatile.Read(ref ReadLong(OffsetPublished));
        while (consumed < published && count < maxItems)
        {
            byte* slot = GetSlotPointer(consumed);
            int length = Volatile.Read(ref *(int*)slot);
            if (length <= 0 || length > _slotCapacity)
            {
                Interlocked.Increment(ref ReadLong(OffsetDropped));
                Interlocked.Exchange(ref ReadLong(OffsetConsumed), consumed + 1);
                consumed++;
                continue;
            }

            try
            {
                var reader = new PayloadReader(slot + SlotHeaderSize, length);
                output.Add(ReadItem(ref reader));
            }
            catch
            {
                Interlocked.Increment(ref ReadLong(OffsetDropped));
            }

            Interlocked.Exchange(ref ReadLong(OffsetConsumed), consumed + 1);
            consumed++;
            count++;
        }
        return count;
    }

    public void SetLastError(string error)
    {
        ThrowIfDisposed();
        string text = error ?? "";
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        int length = Math.Min(bytes.Length, MaxErrorBytes);
        fixed (byte* source = bytes)
        {
            byte* destination = _basePointer + OffsetError;
            Buffer.MemoryCopy(source, destination, MaxErrorBytes, length);
        }
        Volatile.Write(ref ReadInt(OffsetErrorLength), length);
    }

    public string GetLastError()
    {
        ThrowIfDisposed();
        int length = Volatile.Read(ref ReadInt(OffsetErrorLength));
        length = length < 0 ? 0 : Math.Min(length, MaxErrorBytes);
        return length == 0
            ? ""
            : Encoding.UTF8.GetString(_basePointer + OffsetError, length);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _writer?.Dispose();
        _scratch?.Dispose();
        if (_hasPointer)
        {
            _viewHandle.ReleasePointer();
            _hasPointer = false;
        }
        _view.Dispose();
        _mapping.Dispose();
    }

    private static int ValidateSlotCount(int slotCount)
    {
        if (slotCount < 2)
            throw new ArgumentOutOfRangeException(nameof(slotCount));
        if ((slotCount & (slotCount - 1)) != 0)
            throw new ArgumentException("共享内存槽位数必须是 2 的幂", nameof(slotCount));
        return slotCount;
    }

    private byte* GetSlotPointer(long sequence)
    {
        long index = sequence & _slotMask;
        return _basePointer + HeaderSize + index * _slotStride;
    }

    private ref int ReadInt(int offset) => ref *(int*)(_basePointer + offset);
    private ref long ReadLong(int offset) => ref *(long*)(_basePointer + offset);

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(RawInputSharedRingBuffer));
    }

    private void WriteItem(InputItem item)
    {
        _writer.Write(item.IsMouse ? (byte)1 : (byte)0);
        _writer.Write(item.Ticks);
        if (item.IsMouse)
        {
            var mouse = item.Mouse;
            _writer.Write(mouse.Device.ToInt64());
            _writer.Write(mouse.PointerId);
            _writer.Write(mouse.X);
            _writer.Write(mouse.Y);
            _writer.Write(mouse.Down);
            _writer.Write(mouse.Up);
            _writer.Write(mouse.Move);
            _writer.Write(mouse.ButtonFlags);
            _writer.Write(mouse.Extra);
            _writer.Write(mouse.LeftDown);
            _writer.Write(mouse.Flags);
            _writer.Write(mouse.RawX);
            _writer.Write(mouse.RawY);
            _writer.Write(mouse.Injected);
            _writer.Write(mouse.Promoted);
            return;
        }

        IReadOnlyList<RawHidTouch.RawFrame> frames =
            item.Frames ?? Array.Empty<RawHidTouch.RawFrame>();
        _writer.Write(frames.Count);
        foreach (var frame in frames)
        {
            _writer.Write(frame.SubIndex);
            _writer.Write(frame.SubCount);
            _writer.Write(frame.CountZero);
            _writer.Write(frame.ScanTime.HasValue);
            if (frame.ScanTime.HasValue)
                _writer.Write(frame.ScanTime.Value);
            WriteString(frame.Device);
            _writer.Write(frame.ContactCount);
            _writer.Write(frame.DeviceHandle.ToInt64());
            WriteString(frame.DeviceName);
            _writer.Write(frame.Contacts.Count);
            foreach (var contact in frame.Contacts)
            {
                _writer.Write(contact.Link);
                _writer.Write(contact.HasCid);
                _writer.Write(contact.ContactId);
                _writer.Write(contact.Down);
                _writer.Write(contact.XLogical);
                _writer.Write(contact.YLogical);
                _writer.Write(contact.XLogMax);
                _writer.Write(contact.YLogMax);
                _writer.Write(contact.WLogical);
                _writer.Write(contact.HLogical);
                _writer.Write(contact.Pressure01.HasValue);
                if (contact.Pressure01.HasValue)
                    _writer.Write(contact.Pressure01.Value);
                _writer.Write(contact.XLogMin);
                _writer.Write(contact.YLogMin);
                _writer.Write(contact.WLogMax);
                _writer.Write(contact.HLogMax);
            }
        }
    }

    private static InputItem ReadItem(ref PayloadReader reader)
    {
        byte kind = reader.ReadByte();
        long ticks = reader.ReadInt64();
        if (kind == 1)
        {
            var mouse = new RawMouseInput.Event(
                new IntPtr(reader.ReadInt64()),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadBoolean(),
                reader.ReadBoolean(),
                reader.ReadBoolean(),
                reader.ReadUInt16(),
                reader.ReadUInt32(),
                reader.ReadBoolean(),
                reader.ReadUInt16(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                reader.ReadBoolean(),
                reader.ReadBoolean());
            return new InputItem(mouse, ticks);
        }

        int frameCount = reader.ReadInt32();
        if (frameCount < 0 || frameCount > 128)
            throw new InvalidDataException("RawInput frame count 无效");
        var frames = new List<RawHidTouch.RawFrame>(frameCount);
        for (int i = 0; i < frameCount; i++)
        {
            int subIndex = reader.ReadInt32();
            int subCount = reader.ReadInt32();
            bool countZero = reader.ReadBoolean();
            uint? scanTime = reader.ReadBoolean() ? reader.ReadUInt32() : null;
            string device = ReadString(ref reader);
            int frameContactCount = reader.ReadInt32();
            IntPtr deviceHandle = new(reader.ReadInt64());
            string deviceName = ReadString(ref reader);
            int contactCount = reader.ReadInt32();
            if (contactCount < 0 || contactCount > 256)
                throw new InvalidDataException("RawInput contact count 无效");
            var contacts = new List<RawHidTouch.RawContact>(contactCount);
            for (int j = 0; j < contactCount; j++)
            {
                int link = reader.ReadInt32();
                bool hasCid = reader.ReadBoolean();
                int contactId = reader.ReadInt32();
                bool down = reader.ReadBoolean();
                int xLogical = reader.ReadInt32();
                int yLogical = reader.ReadInt32();
                int xLogMax = reader.ReadInt32();
                int yLogMax = reader.ReadInt32();
                int wLogical = reader.ReadInt32();
                int hLogical = reader.ReadInt32();
                double? pressure = reader.ReadBoolean() ? reader.ReadDouble() : null;
                int xLogMin = reader.ReadInt32();
                int yLogMin = reader.ReadInt32();
                int wLogMax = reader.ReadInt32();
                int hLogMax = reader.ReadInt32();
                contacts.Add(new RawHidTouch.RawContact(
                    link, hasCid, contactId, down,
                    xLogical, yLogical, xLogMax, yLogMax,
                    wLogical, hLogical, pressure,
                    xLogMin, yLogMin, wLogMax, hLogMax));
            }
            frames.Add(new RawHidTouch.RawFrame(
                subIndex, subCount, countZero, contacts, scanTime,
                device, frameContactCount, deviceHandle, deviceName));
        }
        return new InputItem(frames, ticks);
    }

    private void WriteString(string? value)
    {
        string text = value ?? "";
        if (!_encodedStrings.TryGetValue(text, out byte[]? bytes))
        {
            bytes = Encoding.UTF8.GetBytes(text);
            if (_encodedStrings.Count < MaxEncodedStringCacheEntries)
                _encodedStrings.Add(text, bytes);
        }
        byte[] encoded = bytes ?? Encoding.UTF8.GetBytes(text);
        _writer.Write(encoded.Length);
        _writer.Write(encoded);
    }

    private static string ReadString(ref PayloadReader reader)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > 64 * 1024)
            throw new InvalidDataException("RawInput string length 无效");
        return reader.ReadString(length);
    }

    private unsafe struct PayloadReader
    {
        private readonly byte* _start;
        private readonly int _length;
        private int _offset;

        public PayloadReader(byte* start, int length)
        {
            _start = start;
            _length = length;
            _offset = 0;
        }

        public byte ReadByte()
        {
            Ensure(1);
            return _start[_offset++];
        }

        public bool ReadBoolean() => ReadByte() != 0;

        public int ReadInt32()
        {
            Ensure(sizeof(int));
            int value;
            Buffer.MemoryCopy(_start + _offset, &value, sizeof(int), sizeof(int));
            _offset += sizeof(int);
            return value;
        }

        public ushort ReadUInt16()
        {
            Ensure(sizeof(ushort));
            ushort value;
            Buffer.MemoryCopy(_start + _offset, &value, sizeof(ushort), sizeof(ushort));
            _offset += sizeof(ushort);
            return value;
        }

        public uint ReadUInt32()
        {
            Ensure(sizeof(uint));
            uint value;
            Buffer.MemoryCopy(_start + _offset, &value, sizeof(uint), sizeof(uint));
            _offset += sizeof(uint);
            return value;
        }

        public long ReadInt64()
        {
            Ensure(sizeof(long));
            long value;
            Buffer.MemoryCopy(_start + _offset, &value, sizeof(long), sizeof(long));
            _offset += sizeof(long);
            return value;
        }

        public double ReadDouble()
        {
            Ensure(sizeof(double));
            double value;
            Buffer.MemoryCopy(_start + _offset, &value, sizeof(double), sizeof(double));
            _offset += sizeof(double);
            return value;
        }

        public string ReadString(int length)
        {
            Ensure(length);
            string value = Encoding.UTF8.GetString(_start + _offset, length);
            _offset += length;
            return value;
        }

        private void Ensure(int count)
        {
            if (count < 0 || _offset > _length - count)
                throw new EndOfStreamException();
        }
    }
}
