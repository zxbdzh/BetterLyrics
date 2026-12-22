using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// Port of encode_payload, encode_wire_multi and decode_wire from pixelbar/wire.py.
// https://github.com/lankongtongmeng/dsh-pixelbar-studio/tree/8183594708cfeb6addaeaded491141e9126390a0
// MIT, see PixelBar.Studio/LICENSE. This codec never selects a slot or talks to USB.
internal sealed class HaloPixels
{
    public const int Width = HaloScreenFrame.Width, Height = HaloScreenFrame.Height;
    public const int Limit = 20, Bytes = Width * Height / 8, FrameSize = 8 * 133;
    private readonly byte[] _bits = new byte[Bytes];

    internal bool Empty => !_bits.AsSpan().ContainsAnyExcept((byte)0);

    public bool this[int x, int y]
    {
        get => (_bits[(y >> 3) * Width + x] & 1 << (y & 7)) != 0;
        set
        {
            if ((uint)x >= Width || (uint)y >= Height) return;
            ref byte data = ref _bits[(y >> 3) * Width + x];
            var bit = (byte)(1 << (y & 7));
            data = value ? (byte)(data | bit) : (byte)(data & ~bit);
        }
    }

    public static byte[] Encode(IReadOnlyList<HaloPixels> frames, int delay, byte category = 2)
    {
        if (frames.Count is < 1 or > Limit || delay is < 1 or > 65535 || category is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(frames));
        var blob = new byte[FrameSize * frames.Count];
        for (var i = 0; i < frames.Count * 8; i++)
        {
            var record = blob.AsSpan(i * 133, 133);
            record[0] = category;
            record[2] = (byte)i;
            BinaryPrimitives.WriteUInt16BigEndian(record[3..], (ushort)delay);
            frames[i / 8]._bits.AsSpan((i % 8) * 128, 128).CopyTo(record[5..]);
        }
        return blob;
    }

    public static HaloPixels[] Decode(ReadOnlySpan<byte> blob, out int delay, out byte category)
    {
        if (blob.Length is < FrameSize or > Limit * FrameSize || blob.Length % FrameSize != 0)
            throw new InvalidDataException();
        var frames = new HaloPixels[blob.Length / FrameSize];
        category = blob[0];
        delay = BinaryPrimitives.ReadUInt16BigEndian(blob[3..]);
        if (category is < 1 or > 8 || delay == 0) throw new InvalidDataException();
        for (var i = 0; i < frames.Length * 8; i++)
        {
            var record = blob.Slice(i * 133, 133);
            if (record[0] != category || record[1] != 0 || record[2] != i ||
                BinaryPrimitives.ReadUInt16BigEndian(record[3..]) != delay)
                throw new InvalidDataException();
            if (i % 8 == 0) frames[i / 8] = new();
            record[5..].CopyTo(frames[i / 8]._bits.AsSpan((i % 8) * 128));
        }
        return frames;
    }
}
