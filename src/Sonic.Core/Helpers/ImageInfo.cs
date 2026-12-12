namespace Sonic.Core.Helpers;

/// <summary>Reads image dimensions from the file header, without decoding the image.</summary>
public static class ImageInfo
{
    /// <summary>Width and height of a JPEG (from its SOF marker), or null when the bytes aren't a readable JPEG.</summary>
    public static (int Width, int Height)? JpegSize(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return null;
        var i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xFF) return null;
            var marker = data[i + 1];
            if (marker == 0xFF) { i++; continue; }
            // Markers without a length.
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; }
            var length = (data[i + 2] << 8) | data[i + 3];
            if (length < 2) return null;
            // SOF0..SOF15, except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                var height = (data[i + 5] << 8) | data[i + 6];
                var width = (data[i + 7] << 8) | data[i + 8];
                return width > 0 && height > 0 ? (width, height) : null;
            }

            i += 2 + length;
        }

        return null;
    }
}
