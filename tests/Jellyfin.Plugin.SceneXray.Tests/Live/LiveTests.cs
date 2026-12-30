using System.Diagnostics;
using Jellyfin.Plugin.SceneXray.Configuration;
using Jellyfin.Plugin.SceneXray.Services;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.SceneXray.Tests.Live;

/// <summary>The plugin with its real parts together: web server, browser and ffmpeg.</summary>
public class LiveTests(LiveServer server, ITestOutputHelper output) : IClassFixture<LiveServer>
{
    [Needs("XRAY_TEST_CHROME")]
    public async Task TheLiveUpdatesSettingDoesWhatItSays()
    {
        string profile = Path.Combine(server.Dir, "chrome");
        var start = new ProcessStartInfo(Tools.Chrome!) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "--headless=new", "--no-sandbox", "--disable-gpu", "--disable-dev-shm-usage", "--no-first-run", "--remote-debugging-port=0", "--user-data-dir=" + profile, server.Url + "/test/toggle" })
        {
            start.ArgumentList.Add(a);
        }

        using var chrome = Process.Start(start)!;
        _ = chrome.StandardError.ReadToEndAsync();
        _ = chrome.StandardOutput.ReadToEndAsync();
        string results;
        try
        {
            results = await server.BrowserResults.Task.WaitAsync(TimeSpan.FromSeconds(90));
        }
        finally
        {
            chrome.Kill(entireProcessTree: true);
            await chrome.WaitForExitAsync();
        }

        output.WriteLine(results);
        Assert.DoesNotContain("FAILED", results, StringComparison.Ordinal);
        Assert.Equal(12, results.Split('\n').Length); // every check ran
    }

    /// <summary>A waiting player asks every 10 s at most, so a request may cost little, however long the queue is.</summary>
    [Fact]
    public async Task AskingForDataCostsTheServerLittle()
    {
        var waiting = Guid.NewGuid();
        for (int i = 0; i < 5000; i++)
        {
            _ = server.Queue.Enqueue(Guid.NewGuid(), QueuePriority.Library);
        }

        _ = server.Queue.Enqueue(waiting, QueuePriority.Library);
        using var http = new HttpClient();
        string url = $"{server.Url}/SceneXray/Items/{waiting:N}/Timeline";
        Assert.Contains("\"State\":\"queued\"", await (await http.GetAsync(url)).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        for (int i = 0; i < 500; i++)
        {
            (await http.GetAsync(url)).Dispose(); // warm up
        }

        const int Requests = 2000;
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        for (int i = 0; i < Requests; i++)
        {
            (await http.GetAsync(url)).Dispose();
        }

        double ms = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds / Requests;
        output.WriteLine($"{ms:F2} ms of CPU per request, the client's half included");
        Assert.True(ms < 5, $"{ms:F2} ms of CPU per request"); // 100 waiting players: 5% of a core
    }

    [Needs("XRAY_TEST_FFMPEG")]
    public async Task SongsAreFoundInATitlesAudioAndTheStepReportsProgress()
    {
        const int Rate = 22050, SongSeconds = 40, TitleSeconds = 600;
        string dir = Directory.CreateDirectory(Path.Combine(server.Dir, "media")).FullName;
        var songs = Enumerable.Range(0, 8).Select(i => Tune(new Random(100 + i), SongSeconds, Rate)).ToList();
        for (int i = 0; i < songs.Count; i++)
        {
            string file = Path.Combine(dir, $"song{i}.wav");
            WriteWav(file, songs[i], Rate);
            server.Library.Add(new Audio { Id = Guid.NewGuid(), Name = "Song " + i, Path = file });
        }

        // 10 minutes of noise with three of the songs in it, encoded as a title's audio would be.
        var placed = new[] { (Song: 2, At: 50), (Song: 5, At: 250), (Song: 7, At: 500) };
        var random = new Random(5);
        var audio = new float[TitleSeconds * Rate];
        for (int i = 0; i < audio.Length; i++)
        {
            audio[i] = (float)((random.NextDouble() - 0.5) * 0.1);
        }

        foreach (var (song, at) in placed)
        {
            for (int i = 0; i < songs[song].Length; i++)
            {
                audio[(at * Rate) + i] += songs[song][i];
            }
        }

        string wav = Path.Combine(dir, "title.wav"), title = Path.Combine(dir, "title.m4a");
        WriteWav(wav, audio, Rate);
        using (var encode = Process.Start(Tools.Ffmpeg!, ["-loglevel", "error", "-y", "-i", wav, "-c:a", "aac", "-b:a", "128k", title]))
        {
            await encode.WaitForExitAsync();
            Assert.Equal(0, encode.ExitCode);
        }

        var cfg = new PluginConfiguration();
        await server.Music.IndexLibraryAsync(cfg, new Progress<double>(), CancellationToken.None);
        Assert.Equal(songs.Count, server.Music.IndexedSongs);

        var reports = new Reports();
        var found = await server.Music.IdentifyAsync(new Movie { Id = Guid.NewGuid(), Name = "Title", Path = title }, cfg, TitleSeconds, reports, CancellationToken.None);
        await Task.Delay(200); // progress arrives on other threads
        output.WriteLine(string.Join(", ", found.Select(f => $"{f.Title} {f.Start}-{f.End}")) + " | progress " + string.Join(' ', reports.All.Select(p => p.ToString("P0", System.Globalization.CultureInfo.InvariantCulture))));

        Assert.Equal(placed.Select(p => "Song " + p.Song), found.Select(f => f.Title));
        Assert.All(found.Zip(placed), x =>
        {
            Assert.Equal(x.Second.At, x.First.Start, 4.0);
            Assert.Equal(x.Second.At + SongSeconds, x.First.End, 4.0);
        });
        Assert.All(reports.All, p => Assert.InRange(p, 0, 1));
        Assert.Contains(reports.All, p => p >= 0.8); // 90% is all the audio read
    }

    /// <summary>A tune of random chords with overtones.</summary>
    private static float[] Tune(Random r, int seconds, int rate)
    {
        var samples = new float[seconds * rate];
        for (int at = 0; at < samples.Length;)
        {
            int length = Math.Min(samples.Length - at, (int)(rate * (0.2 + (r.NextDouble() * 0.4))));
            for (int note = 0; note < 3; note++)
            {
                double hz = 110 * Math.Pow(2, r.Next(36) / 12.0);
                for (int overtone = 1; overtone <= 4; overtone++)
                {
                    double step = 2 * Math.PI * hz * overtone / rate;
                    for (int i = 0; i < length; i++)
                    {
                        samples[at + i] += (float)(Math.Sin(step * i) * 0.12 / overtone * Math.Exp(-2.0 * i / length));
                    }
                }
            }

            at += length;
        }

        return samples;
    }

    private static void WriteWav(string path, float[] samples, int rate)
    {
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8);
        w.Write(36 + (samples.Length * 2));
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples.Length * 2);
        foreach (float s in samples)
        {
            w.Write((short)(Math.Clamp(s, -1f, 1f) * 32000));
        }
    }

    private sealed class Reports : IProgress<double>
    {
        private readonly List<double> _all = [];

        public List<double> All
        {
            get
            {
                lock (_all)
                {
                    return [.. _all];
                }
            }
        }

        public void Report(double value)
        {
            lock (_all)
            {
                _all.Add(value);
            }
        }
    }
}
