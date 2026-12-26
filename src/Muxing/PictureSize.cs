namespace Clippy;

/// <summary>
/// The size of the pictures in a stream, read from its sequence parameter set. What the desktop says
/// about the screen is no substitute: on a scaled one it counts in units that are larger than pixels.
/// </summary>
internal static class PictureSize
{
    /// <summary>Null for a parameter set that is cut short or that makes no sense.</summary>
    public static (int Width, int Height)? Read(ReadOnlySpan<byte> sps, bool hevc)
    {
        var bits = new Bits(sps);
        var (width, height) = hevc ? ReadHevc(ref bits) : ReadH264(ref bits);
        return bits.Failed || width is < 1 or > 16384 || height is < 1 or > 16384 ? null : (width, height);
    }

    /// <summary>ITU-T H.264, 7.3.2.1.1.</summary>
    private static (int, int) ReadH264(ref Bits bits)
    {
        bits.Skip(8); // the NAL header
        var profile = bits.Take(8);
        bits.Skip(16); // constraints, level
        bits.Golomb(); // the id of the set
        var chroma = 1;
        if (profile is 44 or 83 or 86 or 100 or 110 or 118 or 122 or 128 or 134 or 135 or 138 or 139 or 244)
        {
            chroma = bits.Golomb();
            if (chroma == 3)
                bits.Skip(1); // planes coded separately
            bits.Golomb(); // bit depths
            bits.Golomb();
            bits.Skip(1);
            if (bits.Take(1) == 1)
            {
                for (var list = 0; list < (chroma == 3 ? 12 : 8); list++)
                    if (bits.Take(1) == 1)
                        SkipScalingList(ref bits, list < 6 ? 16 : 64);
            }
        }

        bits.Golomb(); // frame numbers
        var orderType = bits.Golomb();
        if (orderType == 0)
        {
            bits.Golomb();
        }
        else if (orderType == 1)
        {
            bits.Skip(1);
            bits.Golomb();
            bits.Golomb();
            for (var i = bits.Golomb(); i > 0 && !bits.Failed; i--)
                bits.Golomb();
        }
        bits.Golomb(); // reference frames
        bits.Skip(1);

        var width = (bits.Golomb() + 1) * 16;
        var height = (bits.Golomb() + 1) * 16;
        var fields = 1;
        if (bits.Take(1) == 0) // interlaced: the height counts one field
        {
            fields = 2;
            bits.Skip(1);
        }
        bits.Skip(1);
        return Crop(ref bits, width, height * fields, chroma is 1 or 2 ? 2 : 1, (chroma == 1 ? 2 : 1) * fields);
    }

    private static void SkipScalingList(ref Bits bits, int size)
    {
        var last = 8;
        for (var i = 0; i < size && last != 0; i++)
        {
            var code = bits.Golomb();
            last = (last + ((code & 1) != 0 ? (code + 1) / 2 : -code / 2)) & 0xFF;
        }
    }

    /// <summary>ITU-T H.265, 7.3.2.2.1.</summary>
    private static (int, int) ReadHevc(ref Bits bits)
    {
        bits.Skip(16 + 4); // the NAL header, the id of the VPS
        var subLayers = bits.Take(3);
        bits.Skip(1 + 88 + 8); // the general profile and level
        var present = subLayers > 0 ? bits.Take(16) : 0;
        for (var i = 0; i < subLayers; i++)
        {
            bits.Skip((present >> (15 - 2 * i) & 1) * 88);
            bits.Skip((present >> (14 - 2 * i) & 1) * 8);
        }

        bits.Golomb(); // the id of the set
        var chroma = bits.Golomb();
        if (chroma == 3)
            bits.Skip(1);
        var width = bits.Golomb();
        var height = bits.Golomb();
        return Crop(ref bits, width, height, chroma is 1 or 2 ? 2 : 1, chroma == 1 ? 2 : 1);
    }

    /// <summary>Encoders work in whole blocks, and say here how much of the last ones is no picture.</summary>
    private static (int, int) Crop(ref Bits bits, int width, int height, int unitX, int unitY)
    {
        if (bits.Take(1) == 0)
            return (width, height);
        var x = bits.Golomb() + bits.Golomb();
        var y = bits.Golomb() + bits.Golomb();
        return (width - x * unitX, height - y * unitY);
    }

    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> data = data;
        private int position; // in bits
        private int zeros;    // whole zero bytes just behind it

        public bool Failed { get; private set; }

        public int Take(int count)
        {
            var value = 0;
            for (; count > 0; count--)
            {
                var at = position >> 3;
                // 00 00 03: the 03 is only there so that the payload cannot look like a start code.
                if ((position & 7) == 0 && zeros >= 2 && at < data.Length && data[at] == 3)
                {
                    position += 8;
                    at++;
                    zeros = 0;
                }
                if (at >= data.Length)
                {
                    Failed = true;
                    return 0;
                }
                value = value << 1 | data[at] >> (7 - (position & 7)) & 1;
                if ((++position & 7) == 0)
                    zeros = data[at] == 0 ? zeros + 1 : 0;
            }
            return value;
        }

        public void Skip(int count)
        {
            for (; count > 0; count--)
                Take(1);
        }

        /// <summary>An unsigned Exp-Golomb code: as many digits behind the first one as zeros before it.</summary>
        public int Golomb()
        {
            var digits = 0;
            while (!Failed && Take(1) == 0)
                digits++;
            if (digits > 24)
                Failed = true;
            return Failed ? 0 : (1 << digits) - 1 + Take(digits);
        }
    }
}
