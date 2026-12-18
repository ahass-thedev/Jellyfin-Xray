using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using Dapper;
using Microsoft.Extensions.Options;
using Xray.Share.Server.Data;

namespace Xray.Share.Server;

/// <summary>
/// Refusals since the process started, for the stats page. Nothing is persisted: a 422 or 429 never
/// reaches the database, and the reasons carry no title or install.
/// </summary>
public static class AdminCounters
{
    private const int Keep = 25;
    private static readonly ConcurrentQueue<(DateTimeOffset At, string Reason)> RecentRejections = new();
    private static long _rejected;
    private static long _limited;

    public static DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;

    public static long RejectedCount => Interlocked.Read(ref _rejected);

    public static long LimitedCount => Interlocked.Read(ref _limited);

    public static ConcurrentDictionary<string, long> LimitedByPath { get; } = new(StringComparer.Ordinal);

    public static IReadOnlyList<(DateTimeOffset At, string Reason)> Rejections => RecentRejections.Reverse().ToList();

    public static void Rejected(string reason)
    {
        Interlocked.Increment(ref _rejected);
        RecentRejections.Enqueue((DateTimeOffset.UtcNow, reason.Length > 200 ? reason[..200] : reason));
        while (RecentRejections.Count > Keep && RecentRejections.TryDequeue(out _))
        {
        }
    }

    public static void Limited(string path)
    {
        Interlocked.Increment(ref _limited);

        // Group by route, not by id: /v1/variants/{id}/... counts as one.
        string route = path.StartsWith("/v1/variants/", StringComparison.Ordinal) ? "/v1/variants/{id}/" + path[(path.LastIndexOf('/') + 1)..] : path;
        LimitedByPath.AddOrUpdate(route, 1, (_, n) => n + 1);
    }
}

/// <summary>
/// A read-only stats page, served only on <see cref="ShareOptions.AdminPort"/> (LAN, behind Keycloak).
/// It shows counts and recent activity, never the stored timelines, hashes or face embeddings, and has
/// no forms: invites stay a command run in the pod.
/// </summary>
public static class AdminPage
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/", async (HttpContext http, Db db, IOptions<ShareOptions> o, CancellationToken ct) =>
        {
            if (!IsAdmin(http, o.Value))
            {
                return Results.NotFound();
            }

            await using var conn = await db.OpenAsync(ct);
            string html = await RenderAsync(conn, ct);
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            return Results.Content(html, "text/html; charset=utf-8");
        });
    }

    /// <summary>The page exists only on the admin port; on the API port it is a 404 like any other path.</summary>
    public static bool IsAdmin(HttpContext http, ShareOptions o) => o.AdminPort > 0 && http.Connection.LocalPort == o.AdminPort;

    private sealed record Count(string Name, long N);

    private sealed record InviteRow(string? Note, bool Revoked, long Installs, long Submissions, long Earned, long Held, DateTime? Last);

    private sealed record SubmissionRow(DateTime CreatedAt, string Key, string Kind, string Status, int Earned, int Held, string? Note);

    private sealed record JobRow(string Kind, string Ref, int Attempts, string? LastError, DateTime RunAfter);

    private static async Task<string> RenderAsync(Npgsql.NpgsqlConnection conn, CancellationToken ct)
    {
        var totals = (await conn.QueryAsync<Count>(new CommandDefinition("""
            select 'Titles' as name, count(*) as n from titles
            union all select 'Variants (cuts)', count(*) from variants
            union all select 'Submissions', count(*) from submissions
            union all select 'Submissions, last 24 h', count(*) from submissions where created_at > now() - interval '24 hours'
            union all select 'Installs', count(*) from installs
            union all select 'Invites, active', count(*) from invites where revoked_at is null
            union all select 'Unknown faces', count(*) from unknown_faces
            union all select 'Jobs queued', count(*) from jobs
            """, cancellationToken: ct))).ToList();

        var byStatus = (await conn.QueryAsync<Count>(new CommandDefinition(
            "select status as name, count(*) as n from submissions group by status order by 2 desc", cancellationToken: ct))).ToList();
        var byTier = (await conn.QueryAsync<Count>(new CommandDefinition(
            "select tier as name, count(*) as n from consensus group by tier order by 2 desc", cancellationToken: ct))).ToList();
        var byKind = (await conn.QueryAsync<Count>(new CommandDefinition(
            "select kind as name, count(*) as n from titles group by kind order by 2 desc", cancellationToken: ct))).ToList();

        var invites = (await conn.QueryAsync<InviteRow>(new CommandDefinition("""
            select i.note, i.revoked_at is not null as revoked,
                   (select count(*) from installs n where n.invite_id = i.id) as installs,
                   count(s.id) as submissions,
                   coalesce(sum(s.earned), 0) as earned,
                   coalesce(sum(s.held), 0) as held,
                   max(s.created_at) as last
            from invites i left join submissions s on s.invite_id = i.id
            group by i.id order by max(s.created_at) desc nulls last, i.created_at
            """, cancellationToken: ct))).ToList();

        var recent = (await conn.QueryAsync<SubmissionRow>(new CommandDefinition("""
            select s.created_at, t.key, t.kind, s.status, s.earned, s.held, i.note
            from submissions s
            join variants v on v.id = s.variant_id
            join titles t on t.id = v.title_id
            left join invites i on i.id = s.invite_id
            order by s.created_at desc limit 30
            """, cancellationToken: ct))).ToList();

        var jobs = (await conn.QueryAsync<JobRow>(new CommandDefinition(
            "select kind, ref, attempts, last_error, run_after from jobs where last_error is not null order by attempts desc, run_after limit 20",
            cancellationToken: ct))).ToList();

        var sb = new StringBuilder();
        sb.Append("""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="refresh" content="60">
            <title>X-Ray sharing</title>
            <style>
            :root{--bg:#fff;--fg:#1d1f23;--mute:#666b73;--line:#e3e5e8;--card:#f6f7f9;--bad:#b3261e;--ok:#1e7a3c}
            @media (prefers-color-scheme:dark){:root{--bg:#141518;--fg:#e8e9eb;--mute:#9a9fa7;--line:#2c2f34;--card:#1c1e22;--bad:#f2867e;--ok:#7fd49a}}
            body{margin:0;background:var(--bg);color:var(--fg);font:14px/1.45 system-ui,-apple-system,sans-serif}
            main{max-width:1100px;margin:0 auto;padding:20px 16px 40px}
            h1{font-size:20px;margin:0 0 4px}h2{font-size:15px;margin:28px 0 8px}
            .mute{color:var(--mute)}.bad{color:var(--bad)}.ok{color:var(--ok)}
            .tiles{display:grid;grid-template-columns:repeat(auto-fill,minmax(150px,1fr));gap:8px;margin-top:16px}
            .tile{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:10px 12px}
            .tile b{display:block;font-size:22px;font-variant-numeric:tabular-nums}
            .wrap{overflow-x:auto}
            table{border-collapse:collapse;width:100%;font-variant-numeric:tabular-nums}
            th,td{text-align:left;padding:5px 8px;border-bottom:1px solid var(--line);white-space:nowrap;vertical-align:top}
            th{font-weight:600;color:var(--mute);font-size:12px}
            td.n,th.n{text-align:right}td.wide{white-space:normal;min-width:240px}
            .pills span{display:inline-block;background:var(--card);border:1px solid var(--line);border-radius:999px;padding:2px 10px;margin:0 6px 6px 0}
            a{color:inherit}
            </style></head><body><main>
            <h1>X-Ray sharing</h1>
            """);
        sb.Append(CultureInfo.InvariantCulture, $"<div class=\"mute\">{E(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture))} · refreshes every minute · <a href=\"/db/\">browse the database</a></div>");

        sb.Append("<div class=\"tiles\">");
        foreach (var t in totals)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<div class=\"tile\"><b>{t.N:N0}</b><span class=\"mute\">{E(t.Name)}</span></div>");
        }

        sb.Append(CultureInfo.InvariantCulture, $"<div class=\"tile\"><b class=\"{(AdminCounters.RejectedCount > 0 ? "bad" : "")}\">{AdminCounters.RejectedCount:N0}</b><span class=\"mute\">Rejected (422) since restart</span></div>");
        sb.Append(CultureInfo.InvariantCulture, $"<div class=\"tile\"><b>{AdminCounters.LimitedCount:N0}</b><span class=\"mute\">Rate-limited (429) since restart</span></div>");
        sb.Append("</div>");

        Pills(sb, "Submissions by status", byStatus);
        Pills(sb, "Consensus by tier", byTier);
        Pills(sb, "Titles by kind", byKind);

        sb.Append("<h2>Invites</h2><div class=\"wrap\"><table><tr><th>Invite</th><th class=\"n\">Installs</th><th class=\"n\">Submissions</th><th class=\"n\">Earned min</th><th class=\"n\">Held min</th><th>Last upload</th></tr>");
        foreach (var i in invites)
        {
            string label = E(i.Note ?? "(no note)") + (i.Revoked ? " <span class=\"bad\">revoked</span>" : "");
            sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{label}</td><td class=\"n\">{i.Installs:N0}</td><td class=\"n\">{i.Submissions:N0}</td><td class=\"n\">{i.Earned:N0}</td><td class=\"n\">{i.Held:N0}</td><td>{When(i.Last)}</td></tr>");
        }

        sb.Append("</table></div>");

        sb.Append("<h2>Latest submissions</h2><div class=\"wrap\"><table><tr><th>When</th><th>Title key</th><th>Kind</th><th>Status</th><th class=\"n\">Earned</th><th class=\"n\">Held</th><th>Invite</th></tr>");
        foreach (var s in recent)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{When(s.CreatedAt)}</td><td>{TitleLink(s.Key)}</td><td>{E(s.Kind)}</td><td>{E(s.Status)}</td><td class=\"n\">{s.Earned:N0}</td><td class=\"n\">{s.Held:N0}</td><td>{E(s.Note ?? "")}</td></tr>");
        }

        if (recent.Count == 0)
        {
            sb.Append("<tr><td colspan=\"7\" class=\"mute\">None yet.</td></tr>");
        }

        sb.Append("</table></div>");

        sb.Append(CultureInfo.InvariantCulture, $"<h2>Rejections since restart <span class=\"mute\">({E(When(AdminCounters.Since.UtcDateTime))}, last 25)</span></h2><div class=\"wrap\"><table><tr><th>When</th><th>Reason</th></tr>");
        var rejections = AdminCounters.Rejections;
        foreach (var (at, reason) in rejections)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{When(at.UtcDateTime)}</td><td class=\"wide\">{E(reason)}</td></tr>");
        }

        if (rejections.Count == 0)
        {
            sb.Append("<tr><td colspan=\"2\" class=\"mute\">None.</td></tr>");
        }

        sb.Append("</table></div>");

        if (!AdminCounters.LimitedByPath.IsEmpty)
        {
            Pills(sb, "429s by route", AdminCounters.LimitedByPath.OrderByDescending(p => p.Value).Select(p => new Count(p.Key, p.Value)).ToList());
        }

        sb.Append("<h2>Failing jobs</h2><div class=\"wrap\"><table><tr><th>Kind</th><th>Ref</th><th class=\"n\">Attempts</th><th>Next try</th><th>Last error</th></tr>");
        foreach (var j in jobs)
        {
            string err = j.LastError is { Length: > 300 } long_ ? long_[..300] + "…" : j.LastError ?? "";
            sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{E(j.Kind)}</td><td>{E(j.Ref)}</td><td class=\"n\">{j.Attempts:N0}</td><td>{When(j.RunAfter)}</td><td class=\"wide bad\">{E(err)}</td></tr>");
        }

        if (jobs.Count == 0)
        {
            sb.Append("<tr><td colspan=\"5\" class=\"ok\">None.</td></tr>");
        }

        sb.Append("</table></div></main></body></html>");
        return sb.ToString();
    }

    private static void Pills(StringBuilder sb, string heading, List<Count> rows)
    {
        sb.Append(CultureInfo.InvariantCulture, $"<h2>{E(heading)}</h2><div class=\"pills\">");
        foreach (var r in rows)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<span>{E(r.Name)} <b>{r.N:N0}</b></span>");
        }

        if (rows.Count == 0)
        {
            sb.Append("<span class=\"mute\">none</span>");
        }

        sb.Append("</div>");
    }

    /// <summary>
    /// Keys are <c>kind:source:id[:sNNeNN]</c> (movie:tmdb:196, episode:tvdb:72227:s11e21): a link to the
    /// source's page for the film or the series; anything else is shown as stored.
    /// </summary>
    public static string TitleLink(string key)
    {
        var p = key.Split(':');
        string? url = p.Length < 3 ? null : (p[0], p[1]) switch
        {
            ("movie", "tmdb") when IsDigits(p[2]) => "https://www.themoviedb.org/movie/" + p[2],
            ("movie", "imdb") when p[2].StartsWith("tt", StringComparison.Ordinal) && IsDigits(p[2][2..]) => "https://www.imdb.com/title/" + p[2] + "/",
            ("episode", "tmdb") when IsDigits(p[2]) => "https://www.themoviedb.org/tv/" + p[2],
            ("episode", "tvdb") when IsDigits(p[2]) => "https://thetvdb.com/dereferrer/series/" + p[2],
            _ => null,
        };
        return url is null ? E(key) : $"<a href=\"{url}\" rel=\"noreferrer\" target=\"_blank\">{E(key)}</a>";
    }

    private static bool IsDigits(string s) => s.Length is > 0 and < 12 && s.All(char.IsAsciiDigit);

    private static string When(DateTime? utc) => utc is { } t
        ? E(DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
        : "<span class=\"mute\">never</span>";

    private static string E(string s) => WebUtility.HtmlEncode(s);
}
