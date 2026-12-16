using System.IO.Compression;
using System.Text;

namespace MCLauncher.Core.Tests.Support;

internal static class ZipBuilder
{
    public static void Create(string path, params (string Name, string Content)[] entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }

    public static void WriteLevelDat(string path, string levelName, string versionName)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionMode.Compress);
        using var writer = new BinaryWriter(gzip, Encoding.UTF8);

        // NBT tag id：0 end / 1 byte / 2 short / 3 int / 4 long / 5 float / 8 string / 9 list / 10 compound / 11 int[] / 12 long[]
        writer.Write((byte)10);
        WriteString(writer, string.Empty);

        writer.Write((byte)10);
        WriteString(writer, "Data");

        writer.Write((byte)8);
        WriteString(writer, "LevelName");
        WriteString(writer, levelName);

        writer.Write((byte)10);
        WriteString(writer, "Version");

        writer.Write((byte)8);
        WriteString(writer, "Name");
        WriteString(writer, versionName);

        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((byte)(bytes.Length >> 8));
        writer.Write((byte)bytes.Length);
        writer.Write(bytes);
    }

    // LevelName 前面有一堆标签，用来验证 gzip 流不能 Seek 的跳过逻辑
    public static void WriteLevelDatWithPayload(string path, string levelName, string versionName)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionMode.Compress);
        using var writer = new BinaryWriter(gzip, Encoding.UTF8);

        // NBT tag id：0 end / 1 byte / 2 short / 3 int / 4 long / 5 float / 8 string / 9 list / 10 compound / 11 int[] / 12 long[]
        writer.Write((byte)10);
        WriteString(writer, string.Empty);

        writer.Write((byte)10);
        WriteString(writer, "Data");

        writer.Write((byte)3);
        WriteString(writer, "DataVersion");
        WriteInt32BigEndian(writer, 3465);

        writer.Write((byte)4);
        WriteString(writer, "Time");
        WriteInt64BigEndian(writer, 123456789);

        writer.Write((byte)1);
        WriteString(writer, "GameType");
        writer.Write((byte)0);

        writer.Write((byte)2);
        WriteString(writer, "Difficulty");
        writer.Write((byte)0);
        writer.Write((byte)2);

        writer.Write((byte)5);
        WriteString(writer, "SpawnAngle");
        WriteFloatBigEndian(writer, 1.0f);

        writer.Write((byte)10);
        WriteString(writer, "Player");

        writer.Write((byte)5);
        WriteString(writer, "Health");
        WriteFloatBigEndian(writer, 20.0f);

        writer.Write((byte)2);
        WriteString(writer, "foodLevel");
        writer.Write((byte)0);
        writer.Write((byte)20);

        writer.Write((byte)9);
        WriteString(writer, "Pos");
        writer.Write((byte)6);
        WriteInt32BigEndian(writer, 3);
        WriteDoubleBigEndian(writer, 1.5d);
        WriteDoubleBigEndian(writer, 64.0d);
        WriteDoubleBigEndian(writer, -2.25d);

        writer.Write((byte)11);
        WriteString(writer, "UUID");
        WriteInt32BigEndian(writer, 4);
        foreach (var value in new[] { 1, -2, 3, -4 })
        {
            WriteInt32BigEndian(writer, value);
        }

        writer.Write((byte)12);
        WriteString(writer, "LastHidden");
        WriteInt32BigEndian(writer, 2);
        WriteInt64BigEndian(writer, 100);
        WriteInt64BigEndian(writer, 200);

        writer.Write((byte)0);

        writer.Write((byte)8);
        WriteString(writer, "LevelName");
        WriteString(writer, levelName);

        writer.Write((byte)10);
        WriteString(writer, "Version");

        writer.Write((byte)3);
        WriteString(writer, "Id");
        WriteInt32BigEndian(writer, 3465);

        writer.Write((byte)8);
        WriteString(writer, "Name");
        WriteString(writer, versionName);

        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
    }

    private static void WriteInt32BigEndian(BinaryWriter writer, int value)
    {
        writer.Write((byte)(value >> 24));
        writer.Write((byte)(value >> 16));
        writer.Write((byte)(value >> 8));
        writer.Write((byte)value);
    }

    private static void WriteInt64BigEndian(BinaryWriter writer, long value)
    {
        WriteInt32BigEndian(writer, (int)(value >> 32));
        WriteInt32BigEndian(writer, (int)value);
    }

    // NBT 的 float（4 字节）与 double（8 字节）都是大端 IEEE 754，BinaryWriter.Write 默认小端会写出错误数值
    private static void WriteFloatBigEndian(BinaryWriter writer, float value) =>
        WriteInt32BigEndian(writer, BitConverter.SingleToInt32Bits(value));

    private static void WriteDoubleBigEndian(BinaryWriter writer, double value) =>
        WriteInt64BigEndian(writer, BitConverter.DoubleToInt64Bits(value));
}
