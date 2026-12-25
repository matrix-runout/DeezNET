using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Shouldly;

namespace DeezNET.Tests
{
    // what the gateway client does when a request fails on the network, and when Deezer answers with a replacement
    public class GatewayRetryTests
    {
        private const string TRACK = """{"error":[],"results":{"DATA":{"SNG_ID":"1","TRACK_TOKEN":"token1"}}}""";

        private static GWApi GatewayFor(ScriptedGateway deezer)
        {
            return new GWApi(new HttpClient(deezer), "arl") { NetworkRetryDelay = TimeSpan.Zero };
        }

        [Fact]
        public async Task ADroppedConnectionIsTriedAgain()
        {
            ScriptedGateway deezer = new(_ => throw new HttpRequestException("Connection reset"), _ => Ok(TRACK));

            JToken page = await GatewayFor(deezer).GetTrackPage(1);

            page["DATA"]!["SNG_ID"]!.ToString().ShouldBe("1");
            deezer.Calls.ShouldBe(2);
        }

        [Fact]
        public async Task AFailingGatewayIsTriedAgain()
        {
            ScriptedGateway deezer = new(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>Bad Gateway</html>") }, _ => Ok(TRACK));

            JToken page = await GatewayFor(deezer).GetTrackPage(1);

            page["DATA"]!["SNG_ID"]!.ToString().ShouldBe("1");
        }

        [Fact]
        public async Task AConnectionThatStaysDownIsReportedAfterThreeRequests()
        {
            ScriptedGateway deezer = new(_ => throw new HttpRequestException("Connection reset"));

            await Should.ThrowAsync<HttpRequestException>(() => GatewayFor(deezer).GetTrackPage(1));

            deezer.Calls.ShouldBe(3);
        }

        [Fact]
        public async Task ARequestThatChangesSomethingIsNotSentAgain()
        {
            ScriptedGateway deezer = new(_ => throw new HttpRequestException("Connection reset"));

            await Should.ThrowAsync<HttpRequestException>(() => GatewayFor(deezer).AddSongToFavorites(1));

            deezer.Calls.ShouldBe(1);
        }

        [Fact]
        public async Task ACancelledRequestIsNotSentAgain()
        {
            using CancellationTokenSource cancel = new();
            ScriptedGateway deezer = new(_ =>
            {
                cancel.Cancel();
                throw new HttpRequestException("Connection reset");
            });

            await Should.ThrowAsync<OperationCanceledException>(() => GatewayFor(deezer).GetTrackPage(1, cancel.Token));

            deezer.Calls.ShouldBe(1);
        }

        [Fact]
        public async Task ARequestThatTimesOutIsNotSentAgain()
        {
            ScriptedGateway deezer = new(_ => throw new TaskCanceledException("The request timed out", new TimeoutException()));

            await Should.ThrowAsync<TaskCanceledException>(() => GatewayFor(deezer).GetTrackPage(1));

            deezer.Calls.ShouldBe(1);
        }

        [Fact]
        public async Task AReplacementDeezerNamesIsAskedFor()
        {
            ScriptedGateway deezer = new(
                _ => Ok("""{"error":{"DATA_ERROR":"Track replaced"},"results":{},"payload":{"FALLBACK":{"SNG_ID":"2"}}}"""),
                _ => Ok("""{"error":[],"results":{"DATA":{"SNG_ID":"2","TRACK_TOKEN":"token2"}}}"""));

            JToken page = await GatewayFor(deezer).GetTrackPage(1);

            page["DATA"]!["SNG_ID"]!.ToString().ShouldBe("2");
            deezer.Bodies.Select(b => JObject.Parse(b)["SNG_ID"]!.ToString()).ShouldBe(["1", "2"]);
        }

        [Fact]
        public async Task AReplacementOfAReplacementIsNotFollowed()
        {
            ScriptedGateway deezer = new(_ => Ok("""{"error":{"DATA_ERROR":"Track replaced"},"results":{},"payload":{"FALLBACK":{"SNG_ID":"2"}}}"""));

            await Should.ThrowAsync<InvalidIDException>(() => GatewayFor(deezer).GetTrackPage(1));

            deezer.Calls.ShouldBe(2);
        }

        [Theory]
        [InlineData("""{"error":{"DATA_ERROR":"gone"},"results":{}}""")]
        [InlineData("""{"error":{"DATA_ERROR":"gone"},"results":{},"payload":null}""")]
        [InlineData("""{"error":{"DATA_ERROR":"gone"},"results":{},"payload":[]}""")]
        [InlineData("""{"error":{"DATA_ERROR":"gone"},"results":{},"payload":{"FALLBACK":[]}}""")]
        [InlineData("""{"error":{"DATA_ERROR":"gone"},"results":{},"payload":{"FALLBACK":{}}}""")]
        public async Task AnErrorWithoutAReplacementIsReported(string answer)
        {
            ScriptedGateway deezer = new(_ => Ok(answer));

            await Should.ThrowAsync<InvalidIDException>(() => GatewayFor(deezer).GetTrackPage(1));

            deezer.Calls.ShouldBe(1);
        }

        [Fact]
        public async Task ATrackTheGatewayReplacedIsDecryptedWithTheReplacementsKey()
        {
            byte[] plain = new byte[6144 + 5];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)(1 + i % 250);

            ScriptedGateway deezer = new(
                _ => Ok("""{"error":{"DATA_ERROR":"Track replaced"},"results":{},"payload":{"FALLBACK":{"SNG_ID":"2"}}}"""),
                _ => Ok("""{"error":[],"results":{"DATA":{"SNG_ID":"2","TRACK_TOKEN":"token2"}}}"""),
                _ => Ok("""{"error":[],"results":{"checkForm":"fresh","USER":{"USER_ID":1,"OPTIONS":{"license_token":"license"}}}}"""),
                _ => Ok("""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/media/2"}]}]}]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TrackFallbackEdgeCaseTests.Encrypt("2", plain)) });

            HttpClient client = new(deezer);
            Downloader downloader = new(client, new GWApi(client, "arl") { NetworkRetryDelay = TimeSpan.Zero }, new PublicApi(client));

            (await downloader.GetRawTrackBytes(1, Bitrate.MP3_320)).ShouldBe(plain);
        }

        [Theory]
        [InlineData("deezer.pageTrack", true)]
        [InlineData("deezer.getUserData", true)]
        [InlineData("song.getListData", true)]
        [InlineData("search.music", true)]
        [InlineData("page.get", true)]
        [InlineData("playlist.getSongs", true)]
        [InlineData("playlist.create", false)]
        [InlineData("playlist.addSongs", false)]
        [InlineData("playlist.deleteSongs", false)]
        [InlineData("favorite_song.add", false)]
        [InlineData("album.deleteFavorite", false)]
        public void OnlyRequestsThatReadAreSentAgain(string method, bool expected)
        {
            GWApi.IsRead(method).ShouldBe(expected);
        }

        // answers each request with the next step; the last step answers every request after it
        private sealed class ScriptedGateway(params Func<HttpRequestMessage, HttpResponseMessage>[] steps) : HttpMessageHandler
        {
            public int Calls { get; private set; }
            public List<string> Bodies { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
                return steps[Math.Min(Calls++, steps.Length - 1)](request);
            }
        }

        private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
