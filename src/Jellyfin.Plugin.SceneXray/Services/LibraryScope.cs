using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SceneXray.Services;

/// <summary>
/// The libraries a setting such as <c>LibraryIds</c> limits work to, checked against the libraries
/// that exist now. A library that was deleted and added again gets a new id, so a saved pick can
/// point at nothing. The settings page only shows boxes for libraries that exist, so such a pick
/// looks like "none ticked" (all libraries) while the saved setting matches no title at all.
/// Here unknown or malformed ids are dropped, and when none is left the scope is every library,
/// which is what the settings page shows.
/// </summary>
public sealed record LibraryScope(Guid[] Ids, string[] Stale)
{
    /// <summary>True when work covers every library.</summary>
    public bool All => Ids.Length == 0;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Warned = new();

    /// <summary>The scope of <paramref name="setting"/> now, warning once per set of stale ids.</summary>
    public static LibraryScope For(ILibraryManager library, string[]? configured, string setting, ILogger log)
    {
        if (configured is null || configured.Length == 0)
        {
            return new LibraryScope([], []);
        }

        var existing = library.GetVirtualFolders()
            .Select(f => Guid.TryParse(f.ItemId, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty);
        var scope = Resolve(configured, existing);
        if (scope.Stale.Length > 0 && Warned.TryAdd(setting + "|" + string.Join(',', scope.Stale), 0))
        {
            log.LogWarning(
                "X-Ray: {Setting} names {Count} library id(s) that match no library ({Ids}), probably libraries that were removed or added again. They are ignored{Fallback}. Open X-Ray's settings and save to clear them.",
                setting,
                scope.Stale.Length,
                string.Join(", ", scope.Stale),
                scope.All ? ", so every library is used" : string.Empty);
        }

        return scope;
    }

    /// <summary>
    /// The ids to filter an item query's <c>TopParentIds</c> on. Jellyfin files an item under the
    /// physical folder it lives in (its top parent), not under the library, so a library's own id
    /// matches nothing there: each library is widened to its folders, as Jellyfin's own queries do.
    /// Found and fixed by DobeMG (GitHub ahass-thedev/Jellyfin-Xray#2).
    /// </summary>
    public Guid[] TopParentIds(ILibraryManager library) =>
        WithFolders(Ids, id => library.GetItemById(id) is CollectionFolder folder ? folder.PhysicalFolderIds : []);

    /// <summary>The libraries' own ids followed by their folders' ids, without repeats.</summary>
    public static Guid[] WithFolders(IEnumerable<Guid> libraryIds, Func<Guid, IEnumerable<Guid>> foldersOf)
    {
        var ids = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var id in libraryIds)
        {
            if (seen.Add(id))
            {
                ids.Add(id);
            }

            foreach (var folder in foldersOf(id) ?? [])
            {
                if (folder != Guid.Empty && seen.Add(folder))
                {
                    ids.Add(folder);
                }
            }
        }

        return ids.ToArray();
    }

    public static LibraryScope Resolve(IEnumerable<string>? configured, IEnumerable<Guid> existing)
    {
        var known = existing.ToHashSet();
        var ids = new List<Guid>();
        var stale = new List<string>();
        foreach (string raw in configured ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (Guid.TryParse(raw.Trim(), out var id) && known.Contains(id))
            {
                if (!ids.Contains(id))
                {
                    ids.Add(id);
                }
            }
            else
            {
                stale.Add(raw);
            }
        }

        return new LibraryScope(ids.ToArray(), stale.ToArray());
    }
}
