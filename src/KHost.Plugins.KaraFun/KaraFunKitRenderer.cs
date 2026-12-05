using KHost.Abstractions.Models;
using KHost.Abstractions.Services;
using KHost.Common.Media;
using KHost.Plugins.KaraFun.Kit;
using Microsoft.Extensions.DependencyInjection;

namespace KHost.Plugins.KaraFun;

/// <summary>The plugin's renderer: hands the host the kit's stems, for every display. Needs only the
/// file, never the KaraFun session, which lives on <see cref="KaraFunMediaProvider"/>.</summary>
/// <remarks>Its own extension type, so the host binds it as its own singleton; nothing here is
/// started in the constructor.
///
/// <para>Supplies audio and makes no mixing decision. Whether a display takes the stems as they are
/// or needs one stream — keyed, retimed, or with the words burned in from the timing
/// <see cref="KaraFunTimedLyricsProvider"/> hands over — is the host's call, and the host encodes
/// that stream from these same stems.</para></remarks>
public class KaraFunKitRenderer : IMediaRenderer
{
    // Resolved on use: the host's stream service reaches every renderer, this one included, so
    // taking it in the constructor closes a ring the container cannot build.
    private readonly IServiceProvider _services;

    /// <param name="plugin">Unused, and still required: the host builds every extension type with
    /// the plugin's context as a given argument, and ActivatorUtilities refuses a constructor
    /// that has nowhere to put one.</param>
    public KaraFunKitRenderer(IPluginContext plugin, IServiceProvider services)
        : this(plugin, services, unpackRoot: null)
    {
    }

    /// <param name="unpackRoot">Where CD+G songs are unpacked to play; a folder of the system's
    /// temp folder when null. A test passes its own.</param>
    internal KaraFunKitRenderer(IPluginContext plugin, IServiceProvider services, string? unpackRoot)
    {
        _services = services;
        _unpackRoot = unpackRoot ?? Path.Combine(Path.GetTempPath(), "KHost.Plugins.KaraFun", "cdg");
    }

    private readonly string _unpackRoot;

    public bool CanRender(string filePath) => KitFiles.IsAKit(filePath);

    /// <summary>The kit's stems, whatever the target, key or tempo asked for.</summary>
    /// <remarks>Never null: a kit is nothing the host's encoder can open, so declining would only
    /// hand it a file it rejects. <see cref="KitStems.Describe"/> is the one order, and the level each
    /// stem rides at is the mix the host asked for.</remarks>
    public async Task<MediaRendition?> RenderAsync(
        MediaRenderRequest request,
        CancellationToken cancellationToken = default)
    {
        var streams = _services.GetService<IMediaStreamService>()
            ?? throw new InvalidOperationException("The host offers no stream service to write the stems into.");

        var kit = KitContainer.Read(await File.ReadAllBytesAsync(request.FilePath, cancellationToken)).Demux();

        // A CD+G rip has no stems: the host's own CD+G player draws, keys and retimes it.
        if (KitGraphics.Read(kit) is { } cdg)
            return await RenderGraphicsAsync(streams, request, cdg, cancellationToken);

        var oggs = KitStems.Describe(kit);

        if (oggs.Count == 0)
            throw new InvalidOperationException($"'{request.FilePath}' carries no audio stems.");

        var session = await streams.OpenWithoutEncodeAsync(request.FilePath, cancellationToken);

        if (session.WorkingDirectory is not { Length: > 0 } directory)
            throw new InvalidOperationException("The host opened a session with nowhere to write the stems.");

        var stems = new List<StemSource>(oggs.Count);

        for (var index = 0; index < oggs.Count; index++)
        {
            var stream = oggs[index];
            var name = $"stem{stream.Id}.ogg";

            await File.WriteAllBytesAsync(Path.Combine(directory, name), stream.Data, cancellationToken);

            stems.Add(new StemSource(index, stream.Role, streams.BuildArtifactUrl(session.Id, name), LevelFor(stream, request.Mix))
            {
                Voice = stream.Voice,
            });
        }

        return new MediaRendition
        {
            Stems = stems,

            // The whole song, every stem, so a seek is arithmetic rather than a new encode.
            SeekableInPlace = true,
            StartOffset = TimeSpan.Zero,
            Session = session,
        };
    }

    /// <summary>Unpacks the rip where the host's CD+G player can open it (the graphics with the audio
    /// beside them under the same name) and asks the host to encode it, as it would a CD+G of its own.</summary>
    /// <remarks>Unpacked outside the library, under <see cref="_unpackRoot"/>, and only for the
    /// last two songs played: the one on now and the one before, whose encode may still be closing.
    /// The kit itself stays the only copy kept, as for every other song. A re-render of the same
    /// song (a key change, a seek) reuses what is already there.</remarks>
    private async Task<MediaRendition> RenderGraphicsAsync(
        IMediaStreamService streams, MediaRenderRequest request, KitGraphics.CdgSong cdg, CancellationToken cancellationToken)
    {
        var graphics = await UnpackAsync(request.FilePath, cdg, cancellationToken);

        var session = await streams.OpenAsync(
            graphics, request.StartOffset, request.Pitch, request.Tempo, mix: null, cancellationToken);

        return new MediaRendition
        {
            Url = session.PlaylistUrl,
            StartOffset = session.StartOffset,
            Pitch = session.Pitch,
            Tempo = session.Tempo,

            // Cut at the playhead, as the host's own encode is: a seek past it is a new encode.
            SeekableInPlace = false,
            Session = session,
        };
    }

    private static readonly SemaphoreSlim UnpackGate = new(1, 1);

    private async Task<string> UnpackAsync(string kitPath, KitGraphics.CdgSong cdg, CancellationToken cancellationToken)
    {
        var info = new FileInfo(kitPath);
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..16];

        var folder = Path.Combine(_unpackRoot, key);
        var graphics = Path.Combine(folder, "song.cdg");

        await UnpackGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(graphics))
            {
                Directory.CreateDirectory(folder);
                await File.WriteAllBytesAsync(Path.ChangeExtension(graphics, cdg.AudioExtension), cdg.Audio, cancellationToken);

                // The graphics last: their presence is what says the folder is whole.
                await File.WriteAllBytesAsync(graphics + ".part", cdg.Graphics, cancellationToken);
                File.Move(graphics + ".part", graphics, overwrite: true);
            }

            // Touched so the newest two stay, whichever order they were first unpacked in.
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow);
            Prune(keep: folder);
        }
        finally
        {
            UnpackGate.Release();
        }

        return graphics;
    }

    /// <summary>Deletes every unpacked song but <paramref name="keep"/> and the one used before it.</summary>
    private void Prune(string keep)
    {
        var others = new DirectoryInfo(_unpackRoot).EnumerateDirectories()
            .Where(d => !string.Equals(d.FullName, Path.GetFullPath(keep), StringComparison.Ordinal))
            .OrderByDescending(d => d.LastWriteTimeUtc)
            .Skip(1);

        foreach (var old in others)
        {
            try { old.Delete(recursive: true); }
            catch (IOException) { /* still open: taken next time */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The music is the reference the voices are set against and rides at full; a
    /// singer's lead rides at that singer's level when the host sent one.</summary>
    internal static int LevelFor(KitStems.Stem stem, AudioMix? mix) => mix is not null
        ? mix.VolumeFor(stem.Role, stem.Voice)
        : stem.Role switch
        {
            AudioTrackRole.Lead => AudioMix.DefaultLeadVolume,
            AudioTrackRole.Backing => AudioMix.DefaultBackingVolume,
            _ => AudioMix.MaxVolume,
        };
}
