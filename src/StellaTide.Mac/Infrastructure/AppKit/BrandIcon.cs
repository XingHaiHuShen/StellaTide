using System.Buffers.Binary;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Infrastructure.AppKit;

internal static class BrandIcon
{
    // Use the lossless high-density PNGs in the existing brand assets. AppKit
    // uses the menu image's alpha mask to match light, dark and selected states.
    internal static byte[] Png(bool template)
    {
        var name = template ? "StellaTide.Template.ico" : "StellaTide.Icon.ico";
        using var stream = typeof(BrandIcon).Assembly.GetManifestResourceStream(name)!;
        using var reader = new BinaryReader(stream);
        stream.Position = 4;
        int count = reader.ReadUInt16();
        for (int i = 0; i < count; i++)
        {
            var entry = reader.ReadBytes(16);
            if (entry[0] != 64 || entry[1] != 64) continue;
            int length = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(8));
            stream.Position = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(12));
            return reader.ReadBytes(length);
        }
        throw new InvalidDataException("Missing brand image.");
    }

    internal static nint Load(bool template)
    {
        nint icon = Image(Png(template));
        if (icon == 0) throw new InvalidDataException("Invalid brand image.");
        int size = template ? 18 : 26;
        SetPair(icon, "setSize:", size, size);
        Set(icon, "setTemplate:", template);
        return icon;
    }
}
