using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using KHost.Plugins.KaraFun.Kit;

namespace KHost.Plugins.KaraFun.Tests;

/// <summary>Community kits built to the layouts KaraFun serves, read off real downloads (community
/// 4404, a SoundChoice rip, and 50000, a KaraFun Studio song). Real files are not checked in.</summary>
internal static class CommunityKits
{
    /// <summary>The file list a CD+G kit carries as its timing: names in the text, no labels, no lyrics.</summary>
    internal const string CdgFileList =
        "<?xml version=\"1.0\"?>\n<root><files><file index=\"1\">xml</file><file index=\"2\">cdg.zip</file>"
        + "<file index=\"3\">audio.ogg</file></files></root>\n";

    /// <summary>A CD+G kit: the community magic, the file list, the graphics as zlib, then the audio,
    /// the audio stored before the graphics as KaraFun stores it.</summary>
    /// <param name="seconds">How long the graphics run.</param>
    /// <param name="audioSeconds">How long the audio runs; the graphics' length when null.</param>
    internal static byte[] Cdg(double seconds = 4, double? audioSeconds = null)
        => Build(KitContainer.CdgMagic,
        [
            (1, Encoding.UTF8.GetBytes(CdgFileList)),
            (3, Vorbis(audioSeconds ?? seconds)),
            (2, Zlib(Graphics(seconds))),
        ]);

    /// <summary>The graphics a <see cref="Cdg"/> kit unpacks to: whole packets, each numbered so a
    /// test can tell them apart.</summary>
    internal static byte[] Graphics(double seconds)
    {
        var packets = (int)(seconds * KitGraphics.PacketsPerSecond);
        var data = new byte[packets * KitGraphics.PacketSize];
        for (var i = 0; i < packets; i++) data[i * KitGraphics.PacketSize] = (byte)(i % 251);
        return data;
    }

    /// <summary>A KaraFun Studio song: an ordinary stem kit whose music stem is labelled <c>nbv</c>.</summary>
    internal static byte[] Studio() => Build(KitContainer.Magic,
    [
        (1, Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><root><karaoke version=\"1.0\" producer=\"Recisio\" duration=\"3\">"
            + "<page id=\"1\"><line id=\"1\"><word id=\"1\"><syllabe><start>00:00:01,000</start><end>00:00:02,000</end><text>Elke</text></syllabe></word></line></page>"
            + "</karaoke><files><file index=\"1\" label=\"xml\">xml</file><file index=\"8\" label=\"nbv.ogg\">nbv.ogg</file>"
            + "<file index=\"9\" label=\"bv.ogg\">bv.ogg</file><file index=\"10\" label=\"ld.ogg\">ld.ogg</file></files></root>")),
        (8, Vorbis(3)),
        (9, Vorbis(3)),
        (10, Vorbis(3)),
    ]);

    /// <summary>Just enough Ogg Vorbis to read a length from: an identification header at 44.1 kHz
    /// and a last page whose granule position is the sample count.</summary>
    internal static byte[] Vorbis(double seconds)
    {
        using var ms = new MemoryStream();
        ms.Write(Page(0, [.. "\u0001vorbis"u8, 0, 0, 0, 0, 2, .. LittleEndian(44100), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xB8, 1]));
        ms.Write(Page((long)(seconds * 44100), [1, 2, 3, 4]));
        return ms.ToArray();
    }

    private static byte[] Page(long granule, byte[] body)
    {
        var page = new byte[27 + 1 + body.Length];
        "OggS"u8.CopyTo(page);
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), granule);
        page[26] = 1;
        page[27] = (byte)body.Length;
        body.CopyTo(page, 28);
        return page;
    }

    private static byte[] LittleEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] Zlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(data);
        return ms.ToArray();
    }

    private static readonly byte[] Flags = new byte[4];

    /// <summary>Magic, then the <c>[id][totalSize]</c> index, then <c>[id][size][4 bytes][data]</c> chunks.</summary>
    private static byte[] Build(byte[] magic, IReadOnlyList<(byte Id, byte[] Data)> chunks)
    {
        using var ms = new MemoryStream();
        ms.Write(magic);
        ms.WriteByte((byte)chunks.Count);
        Span<byte> u32 = stackalloc byte[4];

        foreach (var (id, data) in chunks)
        {
            ms.WriteByte(id);
            BinaryPrimitives.WriteUInt32BigEndian(u32, (uint)data.Length);
            ms.Write(u32);
        }

        foreach (var (id, data) in chunks)
        {
            ms.WriteByte(id);
            BinaryPrimitives.WriteUInt32BigEndian(u32, (uint)data.Length);
            ms.Write(u32);
            ms.Write(Flags);
            ms.Write(data);
        }

        return ms.ToArray();
    }
}
