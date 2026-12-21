using System.Net;
using Shouldly;

namespace DeezNET.Tests
{
    // tagging reads genres from Deezer's public API, which Deezer is closing to unauthenticated callers
    public class GenreLookupTests
    {
        private static Downloader DownloaderFor(HttpMessageHandler publicApi)
        {
            HttpClient client = new(publicApi);
            return new Downloader(client, new GWApi(client, "arl"), new PublicApi(client));
        }

        [Fact]
        public async Task GenresAreReadFromThePublicAlbum()
        {
            Downloader downloader = DownloaderFor(new FakePublicApi(_ => Json("""{"id":1,"genres":{"data":[{"name":"House"},{"name":"Dance"}]}}""")));

            (await downloader.GetGenres(1)).ShouldBe(["House", "Dance"]);
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized, "")]
        [InlineData(HttpStatusCode.Forbidden, "<html>Forbidden</html>")]
        [InlineData(HttpStatusCode.Gone, "")]
        [InlineData(HttpStatusCode.OK, "<html>developers.deezer.com is closed</html>")]
        [InlineData(HttpStatusCode.OK, """{"error":{"type":"OAuthException","message":"An active access token must be used","code":200}}""")]
        public async Task ARefusedLookupReturnsNoGenres(HttpStatusCode status, string body)
        {
            Downloader downloader = DownloaderFor(new FakePublicApi(_ => new HttpResponseMessage(status) { Content = new StringContent(body) }));

            (await downloader.GetGenres(1)).ShouldBeNull();
        }

        [Fact]
        public async Task AnUnreachablePublicApiReturnsNoGenres()
        {
            Downloader downloader = DownloaderFor(new FakePublicApi(_ => throw new HttpRequestException("No such host is known.")));

            (await downloader.GetGenres(1)).ShouldBeNull();
        }

        [Fact]
        public async Task AHungLookupGivesUpAfterTheTimeout()
        {
            Downloader downloader = DownloaderFor(new HungPublicApi());
            downloader.GenreLookupTimeout = TimeSpan.FromMilliseconds(50);

            (await downloader.GetGenres(1)).ShouldBeNull();
        }

        [Fact]
        public async Task AQuotaErrorStopsRetryingAtTheTimeout()
        {
            FakePublicApi publicApi = new(_ => Json("""{"error":{"type":"Exception","message":"Quota limit exceeded","code":4}}"""));
            Downloader downloader = DownloaderFor(publicApi);
            downloader.GenreLookupTimeout = TimeSpan.FromMilliseconds(50);

            (await downloader.GetGenres(1)).ShouldBeNull();
            publicApi.Calls.ShouldBe(1);
        }

        [Fact]
        public async Task TheCallersCancellationStillCancels()
        {
            Downloader downloader = DownloaderFor(new HungPublicApi());
            using CancellationTokenSource caller = new(TimeSpan.FromMilliseconds(50));

            await Should.ThrowAsync<OperationCanceledException>(() => downloader.GetGenres(1, caller.Token));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

        private sealed class FakePublicApi(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
        {
            private int _calls;
            public int Calls => _calls;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _calls);
                return Task.FromResult(respond(request));
            }
        }

        // accepts the connection and never answers
        private sealed class HungPublicApi : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
        }
    }
}
