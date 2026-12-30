using Jellyfin.Plugin.SceneXray.Configuration;
using Jellyfin.Plugin.SceneXray.Services;
using Jellyfin.Plugin.SceneXray.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SceneXray.Tests;

public class QueueTests
{
    [Fact]
    public async Task FfmpegProgressIsReadAndKeptOutOfItsErrors()
    {
        const string Output = "bitrate=  64.0kbits/s\nout_time_us=N/A\nprogress=continue\n[in#0 @ 0x55] Error while decoding: a=b\n"
            + "out_time_us=1500000\nout_time=00:00:01.500000\nout_time_us=90000000\nprogress=end\n";
        var seen = new Seconds();
        string errors = await Sharing.Chromaprint.ReadErrorsAsync(new StringReader(Output), seen, CancellationToken.None);
        Assert.Equal([1.5, 90], seen);
        Assert.Equal("[in#0 @ 0x55] Error while decoding: a=b", errors.Trim());
    }

    /// <summary>
    /// GitHub issue 9: the vote table's keys nearly all collided, so 3,000 songs took 40 s and 10,000 many
    /// minutes. It takes about 0.3 s now; the limit only has to tell the two apart on a busy runner.
    /// </summary>
    [Fact]
    public void ALargeMusicLibraryIsSearchedQuickly()
    {
        var library = Enumerable.Range(0, 3000).Select(i => Audio(new Random(i + 10), 1900)).ToList();
        var random = new Random(1);
        var title = Audio(random, 21800); // 45 minutes
        for (int i = 0; i < 700; i++)
        {
            title[5000 + i] = library[1234][300 + i] ^ (1u << random.Next(32)) ^ (1u << random.Next(32)) ^ (1u << random.Next(32)); // under dialogue
        }

        var matcher = new Sharing.FingerprintMatcher(library);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var found = Assert.Single(matcher.Match(title, 8));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"took {watch.Elapsed}");
        Assert.Equal(1234, found.Track);
        Assert.Equal(5000 * Sharing.FingerprintMatcher.ItemSeconds, found.Start, 3.0); // its 5 s window blurs the edges
    }

    /// <summary>Like Chromaprint: neighbours differ in a few bits, and some bits are set far more often than others.</summary>
    private static uint[] Audio(Random r, int length)
    {
        uint Draw() => Enumerable.Range(0, 32).Aggregate(0u, (v, b) => r.NextDouble() < (b % 3 == 0 ? 0.25 : b % 3 == 1 ? 0.75 : 0.5) ? v | (1u << b) : v);
        var items = new uint[length];
        uint value = Draw();
        for (int i = 0; i < length; i++)
        {
            items[i] = value = r.Next(6) == 0 ? Draw() : value ^ (1u << r.Next(32));
        }

        return items;
    }

    private sealed class Seconds : List<double>, IProgress<double>
    {
        public void Report(double value) => Add(value);
    }

    [Fact]
    public void NewMediaRunsAfterViewersAndBeforeTheBacklog()
    {
        Assert.True(QueuePriority.Playback < QueuePriority.NewMedia);
        Assert.True(QueuePriority.Manual < QueuePriority.NewMedia);
        Assert.True(QueuePriority.NewMedia < QueuePriority.Library);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePlayerIsToldWhetherItMayAskAgain(bool live)
    {
        Assert.True(new PluginConfiguration().LivePlayerUpdates); // on unless an admin turns it off
        var status = PlayerStatus.Of(new QueueStatus("running", 40, 0, null), new PluginConfiguration { LivePlayerUpdates = live });
        Assert.Equal(new PlayerStatus("running", 40, 0, null, live), status);
    }

    [Fact]
    public void TaskProgressMovesDuringATitle()
    {
        // 2,800 titles pending: finished titles alone would show 0% for the first ~28.
        Assert.Equal(0, TaskProgress.Batch(0, 0, 2800));
        Assert.True(TaskProgress.Batch(0, 0.5, 2800) > 0);
        Assert.Equal(50, TaskProgress.Batch(1, 0, 2));
        Assert.Equal(75, TaskProgress.Batch(1, 0.5, 2));
    }

    [Fact]
    public void TaskProgressStaysInRange()
    {
        Assert.Equal(100, TaskProgress.Batch(0, 0, 0));
        Assert.Equal(100, TaskProgress.Batch(2, 1, 2));
        Assert.Equal(0, TaskProgress.Batch(0, -1, 4));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(9, 4)]
    public void SlotsStayInRange(int setting, int expected)
    {
        Assert.Equal(expected, AnalysisQueue.Slots(new PluginConfiguration { MaxConcurrentAnalyses = setting }));
    }

    [Fact]
    public void AFreeSlotMeansNothingIsPaused()
    {
        Assert.Null(Victim(2, new R(QueuePriority.Library, 1)));
    }

    [Fact]
    public void TheBacklogIsPausedBeforeNewMedia()
    {
        var backlog = new R(QueuePriority.Library, 1);
        Assert.Same(backlog, Victim(2, new R(QueuePriority.NewMedia, 2), backlog));
    }

    [Fact]
    public void TheMostRecentlyStartedIsPausedFirst()
    {
        var newer = new R(QueuePriority.Library, 5);
        Assert.Same(newer, Victim(2, new R(QueuePriority.Library, 1), newer));
    }

    [Fact]
    public void ViewersAndAdminsAreNeverPaused()
    {
        Assert.Null(Victim(2, new R(QueuePriority.Playback, 1), new R(QueuePriority.Manual, 2)));
    }

    [Theory]
    [InlineData(true, false, false, true)] // paused for a viewer: it goes on afterwards
    [InlineData(false, true, false, false)] // stopped by an admin
    [InlineData(true, true, false, false)] // stopped while it was being paused: the admin wins
    [InlineData(false, true, true, true)] // Retry pressed before the stopped run had ended
    [InlineData(false, false, false, false)] // the nightly task was cancelled
    public void AStoppedTitleStaysStopped(bool preempted, bool stopped, bool askedAgain, bool expected)
    {
        Assert.Equal(expected, AnalysisQueue.Requeues(preempted, stopped, askedAgain));
    }

    [Fact]
    public async Task StopTakesATitleOutOfTheQueue()
    {
        using var queue = new AnalysisQueue(null!, null!, NullLogger<AnalysisQueue>.Instance);
        var id = Guid.NewGuid();
        Assert.False(queue.Stop(id));
        var waits = queue.Enqueue(id, QueuePriority.Library);
        Assert.Equal("queued", queue.Active(id)?.State);
        Assert.True(queue.Stop(id));
        Assert.False(await waits); // the nightly task goes on with the next one
        Assert.Null(queue.Active(id));
        _ = queue.Enqueue(id, QueuePriority.Manual); // and it can be asked for again
        Assert.Equal("queued", queue.Active(id)?.State);
    }

    [Fact]
    public void TaskProgressCountsSeveralRunningTitles()
    {
        Assert.Equal(50, TaskProgress.Batch(1, 1, 4)); // 1 done, two halfway
    }

    private static R? Victim(int slots, params R[] running) => AnalysisQueue.Victim(running, slots, r => r.P, r => r.Started);

    private sealed record R(QueuePriority P, long Started);
}
