using System;
using System.IO;
using System.Text;

// Build-time only. Numeric resource IDs and DWORD-aligned Win32 .res records.
internal static class InstallerResources
{
    private static void Align(BinaryWriter output)
    {
        while (output.BaseStream.Position % 4 != 0) output.Write((byte)0);
    }

    private static void Record(BinaryWriter output, ushort type, ushort id, byte[] data)
    {
        output.Write(data.Length);
        output.Write(32);
        output.Write(ushort.MaxValue);
        output.Write(type);
        output.Write(ushort.MaxValue);
        output.Write(id);
        output.Write(0);
        output.Write((ushort)(type == 0 ? 0 : 0x1030));
        output.Write((ushort)(type == 0 ? 0 : 0x409));
        output.Write(0L);
        output.Write(data);
        Align(output);
    }

    private static void Block(BinaryWriter writer, string key, ushort length, ushort kind, Action content)
    {
        var stream = writer.BaseStream;
        Align(writer);
        long start = stream.Position;
        writer.Write((ushort)0);
        writer.Write(length);
        writer.Write(kind);
        writer.Write(Encoding.Unicode.GetBytes(key + "\0"));
        Align(writer);
        content();
        long end = stream.Position;
        stream.Position = start;
        writer.Write(checked((ushort)(end - start)));
        stream.Position = end;
    }

    private static byte[] VersionInfo(string version)
    {
        var core = new Version(version.Split('-')[0]);
        uint ms = ((uint)checked((ushort)core.Major) << 16) | checked((ushort)core.Minor);
        uint ls = (uint)checked((ushort)core.Build) << 16;
        using (var buffer = new MemoryStream())
        using (var writer = new BinaryWriter(buffer))
        {
            Action<string, string> text = (key, value) =>
                Block(writer, key, checked((ushort)(value.Length + 1)), 1,
                    () => writer.Write(Encoding.Unicode.GetBytes(value + "\0")));
            Block(writer, "VS_VERSION_INFO", 52, 0, () =>
            {
                foreach (uint word in new uint[] {
                    0xFEEF04BD, 0x10000, ms, ls, ms, ls, 0x3F, 0, 0x40004, 1, 0, 0, 0
                }) writer.Write(word);
                Block(writer, "StringFileInfo", 0, 1, () =>
                    Block(writer, "040904B0", 0, 1, () =>
                    {
                        text("FileDescription", "Final Check Setup");
                        text("ProductName", "Final Check");
                        text("FileVersion", version);
                        text("ProductVersion", version);
                        text("CompanyName", "bluntvoice");
                    }));
                Block(writer, "VarFileInfo", 0, 1, () =>
                    Block(writer, "Translation", 4, 0, () => writer.Write(0x04B00409)));
            });
            return buffer.ToArray();
        }
    }

    private static void Main(string[] args)
    {
        using (var output = new BinaryWriter(File.Create(args[0])))
        using (var ico = new BinaryReader(File.OpenRead(args[2])))
        using (var group = new MemoryStream())
        using (var entries = new BinaryWriter(group))
        {
            Record(output, 0, 0, new byte[0]);
            Record(output, 16, 1, VersionInfo(args[1]));
            Record(output, 24, 1, File.ReadAllBytes(args[3]));
            if (ico.ReadUInt32() != 0x10000) throw new InvalidDataException("Invalid ICO header.");
            int count = ico.ReadUInt16();
            if (count == 0) throw new InvalidDataException("Empty ICO.");
            entries.Write(0x10000);
            entries.Write((ushort)count);
            for (int i = 0; i < count; i++)
            {
                ico.BaseStream.Position = 6 + 16 * i;
                entries.Write(ico.ReadBytes(8));
                int length = ico.ReadInt32();
                entries.Write(length);
                entries.Write((ushort)(i + 1));
                ico.BaseStream.Position = ico.ReadUInt32();
                var image = ico.ReadBytes(length);
                if (length <= 0 || image.Length != length) throw new InvalidDataException("Invalid ICO entry.");
                Record(output, 3, (ushort)(i + 1), image);
            }
            Record(output, 14, 1, group.ToArray());
        }
    }
}
