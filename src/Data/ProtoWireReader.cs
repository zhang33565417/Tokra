#nullable enable

using System;
using System.Text;

namespace TokenStatistic.Data;

/// <summary>
/// Lightweight, zero-dependency Protobuf wire-format reader.
/// Safe against truncated or malformed payloads without throwing exceptions.
/// </summary>
public struct ProtoWireReader
{
    public const int WireTypeVarint = 0;
    public const int WireTypeFixed64 = 1;
    public const int WireTypeLengthDelimited = 2;
    public const int WireTypeStartGroup = 3;
    public const int WireTypeEndGroup = 4;
    public const int WireTypeFixed32 = 5;

    private readonly ReadOnlyMemory<byte> _buffer;
    private int _position;

    public ProtoWireReader(byte[] data)
        : this(data is null ? ReadOnlyMemory<byte>.Empty : new ReadOnlyMemory<byte>(data))
    {
    }

    public ProtoWireReader(ReadOnlyMemory<byte> data)
    {
        _buffer = data;
        _position = 0;
    }

    public bool HasMore => _position < _buffer.Length;
    public int Position => _position;
    public int Length => _buffer.Length;

    public bool TryReadTag(out int fieldNumber, out int wireType)
    {
        fieldNumber = 0;
        wireType = 0;

        if (!HasMore)
        {
            return false;
        }

        if (!TryReadVarint(out ulong tag))
        {
            return false;
        }

        ulong fn = tag >> 3;
        if (fn == 0 || fn > int.MaxValue)
        {
            return false;
        }

        fieldNumber = (int)fn;
        wireType = (int)(tag & 0x07UL);
        return true;
    }

    public bool TryReadVarint(out ulong value)
    {
        value = 0;
        var span = _buffer.Span;
        int shift = 0;

        for (int i = 0; i < 10; i++)
        {
            if (_position >= span.Length)
            {
                return false;
            }

            byte b = span[_position++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        // Varint exceeded 10 bytes (malformed).
        return false;
    }

    public bool TryReadInt64(out long value)
    {
        if (!TryReadVarint(out ulong raw))
        {
            value = 0;
            return false;
        }

        value = unchecked((long)raw);
        return true;
    }

    public bool TryReadLengthDelimited(out ReadOnlyMemory<byte> slice)
    {
        slice = ReadOnlyMemory<byte>.Empty;

        if (!TryReadVarint(out ulong lengthRaw))
        {
            return false;
        }

        if (lengthRaw > int.MaxValue)
        {
            return false;
        }

        int length = (int)lengthRaw;
        if (length < 0 || _position > _buffer.Length - length)
        {
            return false;
        }

        slice = _buffer.Slice(_position, length);
        _position += length;
        return true;
    }

    public bool TryReadBytes(out byte[] bytes)
    {
        if (!TryReadLengthDelimited(out var slice))
        {
            bytes = Array.Empty<byte>();
            return false;
        }

        bytes = slice.ToArray();
        return true;
    }

    public bool TryReadString(out string value)
    {
        if (!TryReadLengthDelimited(out var slice))
        {
            value = string.Empty;
            return false;
        }

        value = slice.IsEmpty ? string.Empty : Encoding.UTF8.GetString(slice.Span);
        return true;
    }

    public bool TryReadSubMessage(out ProtoWireReader subReader)
    {
        if (!TryReadLengthDelimited(out var slice))
        {
            subReader = default;
            return false;
        }

        subReader = new ProtoWireReader(slice);
        return true;
    }

    public bool SkipField(int wireType)
    {
        return SkipField(wireType, 0);
    }

    private bool SkipField(int wireType, int depth)
    {
        if (depth > 32)
        {
            return false;
        }

        switch (wireType)
        {
            case WireTypeVarint:
                return TryReadVarint(out _);

            case WireTypeFixed64:
                if (_position > _buffer.Length - 8)
                {
                    return false;
                }

                _position += 8;
                return true;

            case WireTypeLengthDelimited:
                return TryReadLengthDelimited(out _);

            case WireTypeStartGroup:
                while (TryReadTag(out _, out int nestedWireType))
                {
                    if (nestedWireType == WireTypeEndGroup)
                    {
                        return true;
                    }

                    if (!SkipField(nestedWireType, depth + 1))
                    {
                        return false;
                    }
                }

                return false;

            case WireTypeEndGroup:
                return true;

            case WireTypeFixed32:
                if (_position > _buffer.Length - 4)
                {
                    return false;
                }

                _position += 4;
                return true;

            default:
                return false;
        }
    }
}
