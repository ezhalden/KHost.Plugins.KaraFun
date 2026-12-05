using KHost.Abstractions.Models;
using KHost.Abstractions.Services;
using KHost.Plugins.KaraFun.Kit;
using Microsoft.Extensions.Logging.Abstractions;

namespace KHost.Plugins.KaraFun.Tests;

/// <summary>Community songs come in two layouts. CD+G rips (every brand: SoundChoice, Sunfly, Pop
/// Hits…) arrive as a kit of their own holding the graphics and one audio track; songs made in
/// KaraFun Studio or uploaded as MP3 are ordinary stem kits whose music stem is called <c>nbv</c>.</summary>
public class CommunityKitTests : IDisposable
{
    private readonly IPluginContext _plugin = Substitute.For<IPluginContext>();
    private readonly IServiceProvider _services = Substitute.For<IServiceProvider>();
    private readonly string _directory = Directory.CreateTempSubdirectory("khost-karafun-community").FullName;
    private readonly string _unpacked = Directory.CreateTempSubdirectory("khost-karafun-unpacked").FullName;

    public void Dispose()
    {
        foreach (var directory in new[] { _directory, _unpacked })
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private KaraFunKitRenderer Renderer() => new(_plugin, _services, _unpacked);

    private async Task<string> WriteAsync(string name, byte[] bytes)
    {
        var path = Path.Combine(_directory, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    // ---- the container ----

    [Fact]
    public void Read_ACdgKit_IsReadLikeAnyOther()
    {
        var streams = KitContainer.Read(CommunityKits.Cdg()).Demux();

        Assert.Equal(["xml", "ogg", "bin"], streams.Select(s => s.Kind));
    }

    [Fact]
    public void Read_SomethingElse_IsStillRefused()
        => Assert.Throws<InvalidDataException>(() => KitContainer.Read(new byte[] { 0x01, 0xAB, 0xCD, 0, 0, 0 }));

    [Fact]
    public void Graphics_ACdgKit_UnpacksTheGraphicsAndKeepsTheAudio()
    {
        var streams = KitContainer.Read(CommunityKits.Cdg(seconds: 4)).Demux();

        var song = KitGraphics.Read(streams);

        Assert.NotNull(song);
        Assert.Equal(CommunityKits.Graphics(4), song.Graphics);
        Assert.Equal(CommunityKits.Vorbis(4), song.Audio);
        Assert.Equal(".ogg", song.AudioExtension);
    }

    [Fact]
    public void Graphics_AStemKit_HasNone()
        => Assert.Null(KitGraphics.Read(KitContainer.Read(CommunityKits.Studio()).Demux()));

    [Fact]
    public void Length_IsTheLongerOfTheGraphicsAndTheAudio()
    {
        var song = KitGraphics.Read(KitContainer.Read(CommunityKits.Cdg(seconds: 4, audioSeconds: 9)).Demux())!;

        Assert.Equal(9, KitGraphics.Length(song)!.Value.TotalSeconds, precision: 2);
    }

    // ---- the Studio layout ----

    [Fact]
    public void Stems_AStudioSongsMusic_IsTheInstrumental()
    {
        var stems = KitStems.Describe(KitContainer.Read(CommunityKits.Studio()).Demux());

        Assert.Equal(
            [(AudioTrackRole.Music, KitStems.InstrumentalName), (AudioTrackRole.Backing, KitStems.BackingName), (AudioTrackRole.Lead, KitStems.LeadName)],
            stems.Select(s => (s.Role, s.Name)));
    }

    // ---- the probe ----

    [Fact]
    public async Task Probe_ACdgKit_IsOneMusicTrack_AsLongAsTheSong()
    {
        var kit = await WriteAsync("community-4404.kit", CommunityKits.Cdg(seconds: 4, audioSeconds: 5));

        var probe = await new KaraFunKitProbe(_plugin, NullLogger<KaraFunKitProbe>.Instance).ProbeAsync(kit);

        Assert.NotNull(probe);
        var track = Assert.Single(probe.AudioTracks);
        Assert.Equal(AudioTrackRole.Music, track.Role);
        Assert.Equal(5, probe.Duration!.Value.TotalSeconds, precision: 2);
    }

    // ---- the words ----

    /// <summary>The words are in the graphics: answering with no timing keeps the screen on the
    /// song's own picture rather than drawing a backdrop over it.</summary>
    [Fact]
    public async Task TimedLyrics_ACdgKit_HasNone()
    {
        var kit = await WriteAsync("community-4404.kit", CommunityKits.Cdg());

        Assert.Null(await new KaraFunTimedLyricsProvider(_plugin, NullLogger<KaraFunTimedLyricsProvider>.Instance)
            .GetTimedLyricsAsync(kit));
    }

    // ---- playing it ----

    private IMediaStreamService Streams()
    {
        var streams = Substitute.For<IMediaStreamService>();
        streams.OpenAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<AudioMix?>(), Arg.Any<CancellationToken>())
            .Returns(call => new MediaStreamSession
            {
                Id = "session-1",
                SourcePath = call.ArgAt<string>(0),
                PlaylistUrl = "http://host/media/session-1/index.m3u8",
                WorkingDirectory = null,
                StartOffset = call.ArgAt<TimeSpan>(1),
                Pitch = call.ArgAt<int>(2),
                Tempo = call.ArgAt<int>(3),
            });
        _services.GetService(typeof(IMediaStreamService)).Returns(streams);
        return streams;
    }

    /// <summary>The host's own CD+G player does the drawing, the keying and the retiming: it is
    /// handed the graphics with the audio beside them under the same name.</summary>
    [Fact]
    public async Task Render_ACdgKit_HandsTheHostTheGraphicsToPlay_KeyedAndRetimed()
    {
        var kit = await WriteAsync("community-4404.kit", CommunityKits.Cdg());
        var streams = Streams();

        var rendition = await Renderer().RenderAsync(new MediaRenderRequest
        {
            FilePath = kit,
            StartOffset = TimeSpan.FromSeconds(30),
            Pitch = -2,
            Tempo = 5,
            Target = new RenderTarget { MixesStems = true },
        });

        Assert.NotNull(rendition);
        Assert.Empty(rendition.Stems);
        Assert.Equal("http://host/media/session-1/index.m3u8", rendition.Url);
        Assert.Equal(TimeSpan.FromSeconds(30), rendition.StartOffset);
        Assert.Equal(-2, rendition.Pitch);
        Assert.Equal(5, rendition.Tempo);
        Assert.False(rendition.SeekableInPlace);

        var call = Assert.Single(streams.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IMediaStreamService.OpenAsync));
        var graphics = (string)call.GetArguments()[0]!;
        Assert.Equal(".cdg", Path.GetExtension(graphics));
        Assert.Equal(CommunityKits.Graphics(4), await File.ReadAllBytesAsync(graphics));
        Assert.Equal(CommunityKits.Vorbis(4), await File.ReadAllBytesAsync(Path.ChangeExtension(graphics, ".ogg")));
        Assert.Equal((TimeSpan.FromSeconds(30), -2, 5), ((TimeSpan)call.GetArguments()[1]!, (int)call.GetArguments()[2]!, (int)call.GetArguments()[3]!));
    }

    /// <summary>Nothing standard and openable is kept beside the library: the unpacked copy lives
    /// in the temp folder, and only the last two songs' copies are kept.</summary>
    [Fact]
    public async Task Render_KeepsOnlyTheLastTwoSongsUnpacked_OutsideTheLibrary()
    {
        var renderer = Renderer();
        var streams = Streams();
        var opened = new List<string>();
        streams.When(s => s.OpenAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<AudioMix?>(), Arg.Any<CancellationToken>()))
            .Do(call => opened.Add(call.ArgAt<string>(0)));

        foreach (var id in new[] { 1, 2, 3 })
            await renderer.RenderAsync(new MediaRenderRequest { FilePath = await WriteAsync($"community-{id}.kit", CommunityKits.Cdg()), Target = new RenderTarget() });

        Assert.All(opened, path => Assert.StartsWith(_unpacked, path));
        Assert.False(File.Exists(opened[0]));
        Assert.True(File.Exists(opened[1]));
        Assert.True(File.Exists(opened[2]));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.cdg", SearchOption.AllDirectories));
    }

    /// <summary>A key change re-renders the same song: it reuses what is unpacked rather than
    /// writing it again.</summary>
    [Fact]
    public async Task Render_TheSameSongTwice_UnpacksItOnce()
    {
        var renderer = Renderer();
        var streams = Streams();
        var kit = await WriteAsync("community-4404.kit", CommunityKits.Cdg());

        await renderer.RenderAsync(new MediaRenderRequest { FilePath = kit, Target = new RenderTarget() });
        var first = (string)streams.ReceivedCalls().Last().GetArguments()[0]!;
        var written = File.GetLastWriteTimeUtc(first);

        await renderer.RenderAsync(new MediaRenderRequest { FilePath = kit, Pitch = 1, Target = new RenderTarget() });
        var second = (string)streams.ReceivedCalls().Last().GetArguments()[0]!;

        Assert.Equal(first, second);
        Assert.Equal(written, File.GetLastWriteTimeUtc(second));
    }

    /// <summary>A stem kit plays as before, whatever community it came from.</summary>
    [Fact]
    public async Task Render_AStudioSong_StillHandsBackItsStems()
    {
        var kit = await WriteAsync("community-50000.kit", CommunityKits.Studio());
        var work = Directory.CreateDirectory(Path.Combine(_directory, "session")).FullName;
        var streams = Substitute.For<IMediaStreamService>();
        streams.OpenWithoutEncodeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MediaStreamSession { Id = "s", SourcePath = kit, WorkingDirectory = work, StartOffset = TimeSpan.Zero, Pitch = 0, Tempo = 0 });
        streams.BuildArtifactUrl(Arg.Any<string>(), Arg.Any<string>()).Returns(c => $"http://host/{c.ArgAt<string>(1)}");
        _services.GetService(typeof(IMediaStreamService)).Returns(streams);

        var rendition = await Renderer().RenderAsync(new MediaRenderRequest { FilePath = kit, Target = new RenderTarget() });

        Assert.Equal(3, rendition!.Stems.Count);
        Assert.Null(rendition.Url);
    }
}
