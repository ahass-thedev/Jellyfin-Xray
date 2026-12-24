using System.Net;
using Jellyfin.Plugin.SceneXray.Vision;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SceneXray.Tests;

public class ModelStoreTests
{
    [Fact]
    public void SpeakerModel_ComesFromAFixedCommit() =>
        Assert.Matches("^https://huggingface\\.co/[^/]+/[^/]+/resolve/[0-9a-f]{40}/" + ModelStore.SpeakerModel + "$", ModelStore.SpeakerUrl);

    [Fact]
    public async Task SpeakerModel_WrongFileIsRefusedAndNotKept()
    {
        string root = Directory.CreateTempSubdirectory("xray-models").FullName;
        try
        {
            var http = new StubHttp();
            var store = new ModelStore(root, http, NullLogger.Instance);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.EnsureSpeakerModelAsync(CancellationToken.None));
            Assert.Equal(ModelStore.SpeakerUrl, http.Requested);
            Assert.Empty(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private sealed class StubHttp : HttpMessageHandler, IHttpClientFactory
    {
        public string? Requested { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested = request.RequestUri!.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        }
    }
}
