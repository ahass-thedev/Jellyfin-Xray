using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Serialization;
using Jellyfin.Plugin.SceneXray.Api;
using Jellyfin.Plugin.SceneXray.Configuration;
using Jellyfin.Plugin.SceneXray.Music;
using Jellyfin.Plugin.SceneXray.Services;
using Jellyfin.Plugin.SceneXray.Share;
using Jellyfin.Plugin.SceneXray.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Jellyfin.Plugin.SceneXray.Tests.Live;

/// <summary>
/// The plugin's real controller, queue, store, music service and settings (saved as XML, as Jellyfin does) on
/// a web server, with stand-ins for Jellyfin itself. The queue does not run, so what is queued stays queued.
/// </summary>
public sealed class LiveServer : IAsyncLifetime
{
    private static readonly JsonSerializerOptions ConfigJson = new() { Converters = { new JsonStringEnumConverter() } }; // enums by name, as Jellyfin's API
    private readonly WebApplication _app;
    private int _asked;

    public LiveServer()
    {
        Directory.CreateDirectory(Dir);
        var paths = Stub.Of<IApplicationPaths>((m, _) => m.ReturnType == typeof(string) ? Dir : null);
        var plugin = new Plugin(paths, Stub.Of<IXmlSerializer>(Xml));
        var library = Stub.Of<ILibraryManager>((m, _) => m.Name == "GetItemList" ? Library : null);
        var encoder = Stub.Of<IMediaEncoder>((m, _) => m.Name == "get_EncoderPath" ? Tools.Ffmpeg : null);
        var http = Stub.Of<IHttpClientFactory>((_, _) => new HttpClient());
        var fingerprints = new FingerprintCache(encoder);
        Music = new MusicService(library, encoder, http, fingerprints, NullLogger<MusicService>.Instance);
        var cast = new CastResolver(library, http, NullLogger<CastResolver>.Instance);
        Analysis = new AnalysisService(library, encoder, cast, Music, http, NullLogger<AnalysisService>.Instance);
        var sharing = new SharingService(library, Analysis, fingerprints, NullLogger<SharingService>.Instance);
        Queue = new AnalysisQueue(Analysis, sharing, NullLogger<AnalysisQueue>.Instance);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(library).AddSingleton(encoder).AddSingleton(Music).AddSingleton(Analysis).AddSingleton(sharing).AddSingleton(Queue);
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, SignedIn>("test", null);
        builder.Services.AddAuthorization(o => o.AddPolicy("RequiresElevation", p => p.RequireAuthenticatedUser()));
        builder.Services.AddControllers().AddApplicationPart(typeof(SceneXrayController).Assembly)
            .AddJsonOptions(o => o.JsonSerializerOptions.PropertyNamingPolicy = null);
        _app = builder.Build();
        _app.Use(async (c, next) =>
        {
            if (c.Request.Path.Value!.EndsWith("/Timeline", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _asked);
            }

            await next();
        });
        _app.MapControllers();
        _app.MapPost("/Sessions/Playing/{what?}", () => { });
        _app.MapGet("/test/asked", () => _asked);
        _app.MapPost("/test/queue/{id}", (Guid id) => { _ = Queue.Enqueue(id, QueuePriority.Playback); });
        _app.MapPost("/test/done/{id}/{name}", (Guid id, string name) => Analysis.Store.Save(new XrayTimeline
        {
            ItemId = id,
            People = [new TimelinePerson { PersonId = Guid.NewGuid(), Name = name, Intervals = [[0, 100]], Spans = [[0, 100]] }],
        }));
        _app.MapGet("/test/config", () => Results.Json(plugin.Configuration, ConfigJson));
        _app.MapPost("/test/config", async (HttpContext c) => plugin.UpdateConfiguration((await JsonSerializer.DeserializeAsync<PluginConfiguration>(c.Request.Body, ConfigJson))!));
        _app.MapGet("/test/config.xml", () => File.ReadAllText(plugin.ConfigurationFilePath));
        _app.MapGet("/test/settings", () => Html(Resource(typeof(Plugin).Assembly, "Jellyfin.Plugin.SceneXray.Configuration.configPage.html")
            .Replace("<script type=\"text/javascript\">", Own("jellyfin.html") + "<script type=\"text/javascript\">", StringComparison.Ordinal)));
        _app.MapGet("/test/player", () => Html(Own("player.html")));
        _app.MapGet("/test/toggle", () => Html(Own("toggle.html")));
        _app.MapPost("/test/results", async (HttpContext c) => BrowserResults.TrySetResult(await new StreamReader(c.Request.Body).ReadToEndAsync()));
    }

    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "xray-live-" + Guid.NewGuid().ToString("N"));

    public string Url => _app.Urls.First();

    public MusicService Music { get; }

    public AnalysisService Analysis { get; }

    public AnalysisQueue Queue { get; }

    /// <summary>Gets what Jellyfin's library answers to any query.</summary>
    public List<BaseItem> Library { get; } = [];

    public TaskCompletionSource<string> BrowserResults { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task InitializeAsync() => _app.StartAsync();

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        Directory.Delete(Dir, recursive: true);
    }

    private static object? Xml(MethodInfo method, object?[] args)
    {
        switch (method.Name)
        {
            case "SerializeToFile":
                using (var f = File.Create((string)args[1]!))
                {
                    new XmlSerializer(args[0]!.GetType()).Serialize(f, args[0]);
                }

                return null;
            case "DeserializeFromFile":
                using (var f = File.OpenRead((string)args[1]!))
                {
                    return new XmlSerializer((Type)args[0]!).Deserialize(f);
                }

            default:
                return null;
        }
    }

    private static IResult Html(string s) => Results.Content(s, "text/html");

    private static string Own(string name) => Resource(typeof(LiveServer).Assembly, name);

    private static string Resource(Assembly assembly, string name)
    {
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    private sealed class SignedIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory log, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, log, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "admin")], "test")), "test")));
    }
}

/// <summary>An interface whose every member goes to one function; null becomes the return type's default.</summary>
public class Stub : DispatchProxy
{
    private Func<MethodInfo, object?[], object?> _answer = (_, _) => null;

    public static T Of<T>(Func<MethodInfo, object?[], object?> answer)
        where T : class
    {
        var proxy = Create<T, Stub>();
        ((Stub)(object)proxy)._answer = answer;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        _answer(method!, args ?? []) ?? (method!.ReturnType is { IsValueType: true } t && t != typeof(void) ? Activator.CreateInstance(t) : null);
}

/// <summary>Programs the live tests run, from the environment (tests/tools.sh in CI).</summary>
public static class Tools
{
    public static string? Ffmpeg => Environment.GetEnvironmentVariable("XRAY_TEST_FFMPEG");

    public static string? Chrome => Environment.GetEnvironmentVariable("XRAY_TEST_CHROME");
}

/// <summary>A test that needs a program: skipped where it is not set, but never in CI, where it then fails.</summary>
public sealed class NeedsAttribute : FactAttribute
{
    public NeedsAttribute(string variable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)) && Environment.GetEnvironmentVariable("CI") is null)
        {
            Skip = $"set {variable} to run it";
        }
    }
}
