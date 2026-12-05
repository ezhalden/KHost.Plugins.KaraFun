using System.Buffers.Binary;
using System.IO.Compression;
using System.Xml.Linq;

namespace KHost.Plugins.KaraFun.Kit;

/// <summary>A community song uploaded as a CD+G disc rip: KaraFun keeps the graphics and one audio
/// track in a kit of their own (<see cref="KitContainer.CdgMagic"/>), with a timing stream that holds
/// only the file list. The words are drawn in the graphics, so there is no timing to read.</summary>
/// <remarks>Seen across every brand sampled (SoundChoice, Sunfly, Pop Hits, Stingray, home-made
/// rips): id 1 the file list, <c>cdg.zip</c> the graphics as a zlib stream, <c>audio.ogg</c> the
/// track. Songs made in KaraFun Studio or uploaded as MP3 are ordinary stem kits instead.</remarks>
internal static class KitGraphics
{
    /// <summary>The graphics, unpacked, and the one audio track as stored.</summary>
    /// <param name="AudioExtension">The audio's own extension (<c>.ogg</c>), for a file the host's
    /// CD+G player pairs by name.</param>
    internal sealed record CdgSong(byte[] Graphics, byte[] Audio, string AudioExtension);

    /// <summary>The kit's CD+G graphics and audio, or null for a kit that carries none (a stem kit).</summary>
    /// <exception cref="InvalidDataException">When the kit names graphics but they do not unpack.</exception>
    internal static CdgSong? Read(IReadOnlyList<KitContainer.Stream> streams)
    {
        var files = FileNames(streams);

        var graphics = streams.FirstOrDefault(s => files.TryGetValue(s.Id, out var name) && IsGraphics(name));
        if (graphics is null) return null;

        var audio = streams.FirstOrDefault(s => s.Kind == "ogg")
            ?? throw new InvalidDataException("The kit's CD+G graphics came with no audio.");

        var unpacked = Unpack(graphics.Data, files[graphics.Id]);
        if (unpacked.Length == 0 || unpacked.Length % PacketSize != 0)
            throw new InvalidDataException("The kit's CD+G graphics are not whole packets.");

        return new CdgSong(unpacked, audio.Data, ".ogg");
    }

    /// <summary>Whether the kit is a CD+G song, decided from its file list alone.</summary>
    internal static bool IsCdg(IReadOnlyList<KitContainer.Stream> streams)
        => FileNames(streams).Values.Any(IsGraphics);

    /// <summary>How long the song runs: the longer of the graphics and the audio, since a rip's
    /// audio can carry on past its last screen.</summary>
    internal static TimeSpan? Length(CdgSong song)
    {
        var graphics = TimeSpan.FromSeconds(song.Graphics.Length / (double)(PacketSize * PacketsPerSecond));
        var audio = OggLength(song.Audio);

        return audio is { } a && a > graphics ? a : graphics;
    }

    /// <summary>One CD+G subcode packet.</summary>
    internal const int PacketSize = 24;

    /// <summary>A CD plays 75 sectors a second, four packets each.</summary>
    internal const int PacketsPerSecond = 300;

    private static bool IsGraphics(string name)
        => name.EndsWith(".cdg", StringComparison.OrdinalIgnoreCase)
           || name.EndsWith(".cdg.zip", StringComparison.OrdinalIgnoreCase)
           || name.Equals("cdg.zip", StringComparison.OrdinalIgnoreCase);

    private static byte[] Unpack(byte[] data, string name)
    {
        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return data;

        try
        {
            using var zlib = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("The kit's CD+G graphics do not unpack.", ex);
        }
    }

    /// <summary>The <c>root/files/file</c> names by stream id. A CD+G kit puts the name in the
    /// element's text and gives no <c>label</c>; a stem kit gives both.</summary>
    private static Dictionary<byte, string> FileNames(IReadOnlyList<KitContainer.Stream> streams)
    {
        var names = new Dictionary<byte, string>();
        if (streams.FirstOrDefault(s => s.Kind == "xml") is not { } timing) return names;

        try
        {
            var root = XDocument.Parse(System.Text.Encoding.UTF8.GetString(timing.Data)).Root;
            var files = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "files")?.Elements() ?? [];

            foreach (var file in files)
            {
                if (!byte.TryParse((string?)file.Attribute("index"), out var index)) continue;

                var name = (string?)file.Attribute("label") is { Length: > 0 } label ? label : file.Value.Trim();
                if (name.Length > 0) names.TryAdd(index, name);
            }
        }
        catch (System.Xml.XmlException)
        {
            // An unreadable list names nothing: the kit is treated as a stem kit, as before.
        }

        return names;
    }

    /// <summary>A Vorbis stream's length: the last page's granule position over the sample rate.</summary>
    internal static TimeSpan? OggLength(ReadOnlySpan<byte> ogg)
    {
        var header = ogg.IndexOf("\u0001vorbis"u8);
        if (header < 0 || header + 16 > ogg.Length) return null;

        var rate = BinaryPrimitives.ReadUInt32LittleEndian(ogg[(header + 12)..]);
        if (rate == 0) return null;

        var last = ogg.LastIndexOf("OggS"u8);
        if (last < 0 || last + 14 > ogg.Length) return null;

        var granule = BinaryPrimitives.ReadInt64LittleEndian(ogg[(last + 6)..]);
        return granule > 0 ? TimeSpan.FromSeconds(granule / (double)rate) : null;
    }
}
