using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Denon.App.Core.Models;
using Denon.App.Core.Services;
using Denon.App.Desktop.Services;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// A seek inside a Jukebox track. The app has no seek bar and HEOS has no seek command, so a seek (from the HEOS app)
/// reaches the app only as an HTTP range read on the relay URL of a file HEOS plays as it is (FLAC, WAV, MP3, M4A…).
/// </summary>
public sealed class JukeboxSeekRelayTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "denon-seek-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IDisposable> _disposables = [];

    public JukeboxSeekRelayTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task A_seek_reads_from_the_middle_and_keeps_the_meter_clock_running()
    {
        var payload = Payload(64 * 1024);
        var (relay, url) = await RegisterAsync(payload);
        var starts = 0;
        relay.LocalTrackPlaybackStarted += (_, _) => Interlocked.Increment(ref starts);
        using var http = new HttpClient();

        using (var play = await http.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.OK, play.StatusCode);
            Assert.Equal(payload, await play.Content.ReadAsByteArrayAsync());
        }

        Assert.Equal(1, Volatile.Read(ref starts)); // a read from the start is the track starting

        const int seekTo = 40_000;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(seekTo, null);
        using var seek = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, seek.StatusCode);
        Assert.Equal("bytes", Assert.Single(seek.Headers.AcceptRanges));
        var range = seek.Content.Headers.ContentRange!;
        Assert.Equal(seekTo, range.From);
        Assert.Equal(payload.Length - 1, range.To);
        Assert.Equal(payload.Length, range.Length);
        Assert.Equal(payload[seekTo..], await seek.Content.ReadAsByteArrayAsync());

        // The meters keep their clock: a seek is not a new start (the clock does not know the new position).
        Assert.Equal(1, Volatile.Read(ref starts));
    }

    [Fact]
    public async Task A_seek_replaces_the_read_in_flight_and_does_not_count_as_the_track_end()
    {
        // Large enough that the first read cannot finish while nobody reads it.
        var payload = Payload(32 * 1024 * 1024);
        var (relay, url) = await RegisterAsync(payload);
        var completions = 0;
        relay.LocalTrackStreamCompleted += (_, _) => Interlocked.Increment(ref completions);
        using var http = new HttpClient();

        using var play = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);
        await using var playBody = await play.Content.ReadAsStreamAsync();
        Assert.True(await playBody.ReadAsync(new byte[1024]) > 0);

        var seekTo = payload.Length - 100_000;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(seekTo, null);
        using var seek = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, seek.StatusCode);
        Assert.Equal(payload[seekTo..], await seek.Content.ReadAsByteArrayAsync());

        // The first read was cancelled: its body ends before the whole file.
        var rest = await ReadToEndOrFailAsync(playBody);
        Assert.True(1024 + rest < payload.Length);

        // Neither read is the whole track from the start, so the Jukebox does not move on: the end of a read from
        // the middle cannot be told from a tag probe at the end of the file (TODO: the HEOS app's seek).
        await Task.Delay(300);
        Assert.Equal(0, Volatile.Read(ref completions));

        // The URL still works after a seek, for the next seek or a read from the start.
        using var again = new HttpRequestMessage(HttpMethod.Get, url);
        again.Headers.Range = new RangeHeaderValue(0, 9);
        using var head = await http.SendAsync(again);
        Assert.Equal(HttpStatusCode.PartialContent, head.StatusCode);
        Assert.Equal(payload[..10], await head.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task A_seek_past_the_end_is_refused()
    {
        var payload = Payload(4096);
        var (_, url) = await RegisterAsync(payload);
        using var http = new HttpClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(payload.Length, null);
        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
        Assert.Equal(payload.Length, response.Content.Headers.ContentRange?.Length);
    }

    private static byte[] Payload(int length)
    {
        var payload = new byte[length];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        return payload;
    }

    private async Task<(LocalAudioRelayServer Relay, string Url)> RegisterAsync(byte[] payload)
    {
        var log = new AppLogStore(Path.Combine(_tempDir, $"app-{Guid.NewGuid():N}.log"));
        var settings = new AppSettingsStore(log, Path.Combine(_tempDir, $"settings-{Guid.NewGuid():N}.json"));
        await settings.InitializeAsync();
        await settings.UpdateAsync(s => s.Media.RelayPort = GetFreeTcpPort());

        var file = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.flac");
        await File.WriteAllBytesAsync(file, payload);
        var track = new LocalAudioTrackItem("t1", file, Path.GetFileName(file), "Track", "Artist", ".flac", payload.Length);

        var relay = new LocalAudioRelayServer(new YouTubeMediaService(settings, log), settings, log);
        _disposables.Add(relay);
        var (_, token) = await relay.RegisterLocalTrackAsync(track);
        return (relay, $"http://127.0.0.1:{relay.BoundPort}/local/{token}.flac");
    }

    private static async Task<long> ReadToEndOrFailAsync(Stream body)
    {
        var buffer = new byte[81920];
        long total = 0;
        try
        {
            int read;
            while ((read = await body.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10))) > 0)
            {
                total += read;
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // The relay closed the connection mid-body.
        }

        return total;
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        foreach (var item in Enumerable.Reverse(_disposables))
        {
            item.Dispose();
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }
}
