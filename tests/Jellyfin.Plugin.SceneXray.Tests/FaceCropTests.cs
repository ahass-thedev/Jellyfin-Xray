using Jellyfin.Plugin.SceneXray.Analysis;
using Jellyfin.Plugin.SceneXray.Services;
using Jellyfin.Plugin.SceneXray.Storage;
using Xunit;

namespace Jellyfin.Plugin.SceneXray.Tests;

public class FaceCropTests
{
    private static readonly Guid Item = Guid.Parse("f0bfd829-f50d-14db-9e3d-c3c89bd5d645");
    private static readonly Guid Other = Guid.Parse("3c0d6871-fed9-6ed3-cba0-1324b696a190");
    private static readonly DateTime Now = new(2026, 11, 14, 15, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Before = Now.AddDays(-2);

    // ffmpeg is never reached in these tests: a path that cannot run would fail the crop.
    private static readonly DecodeOptions NoFfmpeg = new("/nonexistent/ffmpeg", "/nonexistent/ffprobe", 1, 200, false, "/nonexistent/dri");

    [Fact]
    public void ANewAnalysisGetsNewNames() =>
        Assert.NotEqual(FaceCrops.PathFor("/d", Item, 3, Now), FaceCrops.PathFor("/d", Item, 3, Before));

    [Fact]
    public void StaleIsOnlyThisItemsEarlierAnalyses()
    {
        var files = new[]
        {
            FaceCrops.PathFor("/d", Item, 0, Now),
            FaceCrops.PathFor("/d", Item, 1, Now),
            FaceCrops.PathFor("/d", Item, 0, Before),
            FaceCrops.PathFor("/d", Other, 0, Before),
            FaceCrops.PathFor("/d", Item, 2, Before) + ".tmp.jpg",
        };

        Assert.Equal([FaceCrops.PathFor("/d", Item, 0, Before)], FaceCrops.Stale(files, Item, Now));
    }

    [Fact]
    public void TheCropIsPaddedAndClampedToTheFrame()
    {
        // A face in the top-left corner: the 40% padding would go past the edge, so it starts at 0.
        Assert.Equal("crop=iw*0.18:ih*0.18:iw*0:ih*0,scale=200:-2", FaceCrops.Filter([0.02f, 0.02f, 0.12f, 0.12f]));
        Assert.Equal("crop=iw*0.18:ih*0.36:iw*0.46:ih*0.22,scale=200:-2", FaceCrops.Filter([0.5f, 0.3f, 0.6f, 0.5f]));
    }

    [Fact]
    public async Task AFaceWithoutABoxGetsNoCrop()
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jpg");
        Assert.False(await FaceCrops.EnsureAsync(NoFfmpeg, "/v.mkv", new UnknownFace { Id = 0 }, file, CancellationToken.None));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task PrepareKeepsCurrentCropsAndDeletesOldOnes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "xray-crops-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string current = FaceCrops.PathFor(dir, Item, 0, Now);
            string old = FaceCrops.PathFor(dir, Item, 0, Before);
            string otherItem = FaceCrops.PathFor(dir, Other, 0, Before);
            foreach (var f in new[] { current, old, otherItem })
            {
                await File.WriteAllTextAsync(f, "jpg");
            }

            var t = new XrayTimeline
            {
                ItemId = Item,
                AnalyzedAt = Now,
                Unknown = [new UnknownFace { Id = 0, ThumbBox = [0.1f, 0.1f, 0.2f, 0.2f] }, new UnknownFace { Id = 1 }],
            };

            // Face 0 already has its crop; face 1 has no box, so it fails without running ffmpeg.
            var (made, failed) = await FaceCrops.PrepareAsync(NoFfmpeg, dir, "/v.mkv", t, CancellationToken.None);

            Assert.Equal((0, 1), (made, failed));
            Assert.True(File.Exists(current));
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(otherItem));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
