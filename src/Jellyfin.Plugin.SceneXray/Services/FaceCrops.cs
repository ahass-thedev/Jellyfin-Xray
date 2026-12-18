using System.Globalization;
using Jellyfin.Plugin.SceneXray.Analysis;
using Jellyfin.Plugin.SceneXray.Storage;

namespace Jellyfin.Plugin.SceneXray.Services;

/// <summary>
/// Face crops for the "Not recognised (admin)" list. Analysis keeps only a time and a box for each unknown
/// face (its frames are 960 px and gone by the end), so a crop is cut from the original file at full
/// resolution. Analysis makes them as its last step, one at a time; the API makes any that are missing
/// (titles pulled from the sharing service, or analysed before 1.6.4), at most two at a time.
/// </summary>
public static class FaceCrops
{
    // Each crop is a full-frame decode (about 200 MB, more on the CPU at 4K); the unknown list asks for all at once.
    private static readonly SemaphoreSlim Gate = new(2, 2);

    /// <summary>The plugin's crop folder.</summary>
    public static string Dir => Path.Combine(Plugin.Instance!.DataDirectory, "thumbs");

    /// <summary>Where the crop for one unknown face of one analysis lives. A new analysis gets new names.</summary>
    public static string PathFor(string dir, Guid itemId, int unknownId, DateTime analyzedAt) =>
        Path.Combine(dir, $"{itemId:N}-{unknownId}-{analyzedAt.Ticks}.jpg");

    /// <summary>Crops of <paramref name="itemId"/> from an earlier analysis, which nothing asks for any more.</summary>
    internal static IEnumerable<string> Stale(IEnumerable<string> files, Guid itemId, DateTime analyzedAt)
    {
        string prefix = $"{itemId:N}-", suffix = $"-{analyzedAt.Ticks}.jpg";
        return files.Where(f =>
        {
            string name = Path.GetFileName(f);
            return name.StartsWith(prefix, StringComparison.Ordinal)
                && !name.EndsWith(suffix, StringComparison.Ordinal)
                && !name.EndsWith(".tmp.jpg", StringComparison.Ordinal); // being written right now
        });
    }

    /// <summary>The crop filter: the face box padded by 40% so hair and chin show, clamped to the frame, 200 px wide.</summary>
    internal static string Filter(float[] box)
    {
        float w = box[2] - box[0], h = box[3] - box[1];
        float x = Math.Max(0, box[0] - (0.4f * w)), y = Math.Max(0, box[1] - (0.4f * h));
        float cw = Math.Min(1 - x, w * 1.8f), ch = Math.Min(1 - y, h * 1.8f);
        static string F(float v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        return $"crop=iw*{F(cw)}:ih*{F(ch)}:iw*{F(x)}:ih*{F(y)},scale=200:-2";
    }

    /// <summary>Makes the crop unless it exists. False when the face has no box or ffmpeg failed.</summary>
    public static async Task<bool> EnsureAsync(DecodeOptions o, string videoPath, UnknownFace u, string file, CancellationToken ct)
    {
        if (File.Exists(file))
        {
            return true;
        }

        if (u.ThumbBox.Length != 4)
        {
            return false;
        }

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another request may have made it while this one waited.
            if (File.Exists(file))
            {
                return true;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);

            // Written under another name and moved, so a request never serves a half-written file.
            string tmp = file + ".tmp.jpg";
            try
            {
                if (!await FrameSource.GrabStillAsync(o, videoPath, u.ThumbTime, Filter(u.ThumbBox), tmp, ct).ConfigureAwait(false))
                {
                    return false;
                }

                File.Move(tmp, file, true);
                return true;
            }
            finally
            {
                File.Delete(tmp);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Makes every missing crop of <paramref name="t"/>, one at a time, and deletes the item's crops from
    /// earlier analyses. Returns how many it made and how many failed.
    /// </summary>
    public static async Task<(int Made, int Failed)> PrepareAsync(DecodeOptions o, string dir, string videoPath, XrayTimeline t, CancellationToken ct)
    {
        int made = 0, failed = 0;
        foreach (var u in t.Unknown)
        {
            string file = PathFor(dir, t.ItemId, u.Id, t.AnalyzedAt);
            if (File.Exists(file))
            {
                continue;
            }

            if (await EnsureAsync(o, videoPath, u, file, ct).ConfigureAwait(false))
            {
                made++;
            }
            else
            {
                failed++;
            }
        }

        if (Directory.Exists(dir))
        {
            foreach (var old in Stale(Directory.EnumerateFiles(dir, "*.jpg"), t.ItemId, t.AnalyzedAt).ToList())
            {
                File.Delete(old);
            }
        }

        return (made, failed);
    }
}
