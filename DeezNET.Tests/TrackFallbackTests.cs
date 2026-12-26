using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Shouldly;

namespace DeezNET.Tests
{
    // Deezer points a track it no longer serves at the same recording under another ID
    public class TrackFallbackTests
    {
        private static Downloader DownloaderFor(FakeDeezer deezer)
        {
            HttpClient client = new(deezer);
            return new Downloader(client, new GWApi(client, "arl"), new PublicApi(client));
        }

        [Fact]
        public async Task ATrackWithNoSourcesDownloadsItsFallback()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, fallback: 2);
            deezer.AddTrack(2, audio: "replacement");

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("replacement");
            deezer.PageCalls.ShouldBe([1, 2]);
        }

        [Fact]
        public async Task AFallbackOfAFallbackIsFollowed()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, fallback: 2);
            deezer.AddTrack(2, fallback: 3);
            deezer.AddTrack(3, audio: "third");

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("third");
        }

        [Fact]
        public async Task ATrackWithSourcesIgnoresItsFallback()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, audio: "original", fallback: 2);
            deezer.AddTrack(2, audio: "replacement");

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("original");
            deezer.PageCalls.ShouldBe([1]);
        }

        [Fact]
        public async Task FallbacksThatPointAtEachOtherStop()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, fallback: 2);
            deezer.AddTrack(2, fallback: 1);

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            // the error is the requested track's, not the fallback's
            error.Message.ShouldContain("Track ID 1 ");
            error.Message.ShouldContain("2002");
            deezer.PageCalls.ShouldBe([1, 2]);
        }

        [Fact]
        public async Task ALongChainOfFallbacksStops()
        {
            FakeDeezer deezer = new();
            for (int id = 1; id <= 10; id++)
                deezer.AddTrack(id, fallback: id + 1);

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            deezer.PageCalls.ShouldBe([1, 2, 3, 4]);
        }

        [Fact]
        public async Task AFallbackDeezerCannotShowReportsTheOriginalTrack()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, fallback: 99);

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            error.Message.ShouldContain("Track ID 1 ");
        }

        [Fact]
        public async Task TheLowerBitrateIsTriedAfterTheFallbacks()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, fallback: 2);
            deezer.AddTrack(2, audio: "lower", onlyAt: Bitrate.MP3_128);

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320, Bitrate.MP3_128);

            Encoding.UTF8.GetString(audio).ShouldBe("lower");
            deezer.PageCalls.ShouldBe([1, 2, 1, 2]);
        }

        [Theory]
        [InlineData("""{"FALLBACK":{"SNG_ID":"42"}}""", 42L)]
        [InlineData("""{"FALLBACK":{"SNG_ID":42}}""", 42L)]
        [InlineData("""{"FALLBACK":{"SNG_ID":"0"}}""", null)]
        [InlineData("""{"FALLBACK":{"SNG_ID":"-5"}}""", null)]
        [InlineData("""{"FALLBACK":{}}""", null)]
        [InlineData("""{"FALLBACK":[]}""", null)]
        [InlineData("""{"FALLBACK":null}""", null)]
        [InlineData("""{}""", null)]
        public void TheFallbackIdIsReadFromTheTrackData(string data, long? expected)
        {
            Downloader.GetFallbackId(JObject.Parse(data)).ShouldBe(expected);
        }

        // the gateway, the media endpoint and the CDN; a track's token is "token" followed by its ID
        private sealed class FakeDeezer : HttpMessageHandler
        {
            private readonly Dictionary<long, (string? audio, long? fallback, Bitrate? onlyAt)> _tracks = [];

            public List<long> PageCalls { get; } = [];

            public void AddTrack(long id, string? audio = null, long? fallback = null, Bitrate? onlyAt = null) => _tracks[id] = (audio, fallback, onlyAt);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Uri uri = request.RequestUri!;

                if (uri.Host == "cdn.test")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(_tracks[long.Parse(uri.Segments[^1])].audio!)) };

                string requestBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

                if (uri.Host == "media.deezer.com")
                {
                    JObject media = JObject.Parse(requestBody);
                    long id = long.Parse(media["track_tokens"]![0]!.ToString()["token".Length..]);
                    string format = media["media"]![0]!["formats"]![0]!["format"]!.ToString();
                    var (audio, _, onlyAt) = _tracks[id];

                    return audio != null && (onlyAt == null || onlyAt.ToString() == format)
                        ? Json($$"""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/{{id}}"}]}]}]}""")
                        : Json("""{"data":[{"errors":[{"code":2002,"message":"Track token has no sufficient rights on requested media"}]}]}""");
                }

                string? method = HttpUtility.ParseQueryString(uri.Query)["method"];
                if (method == "deezer.getUserData")
                    return Json("""{"error":[],"results":{"checkForm":"fresh","USER":{"USER_ID":1,"OPTIONS":{"license_token":"license"}}}}""");

                if (method == "deezer.pageTrack")
                {
                    long id = JObject.Parse(requestBody)["SNG_ID"]!.Value<long>();
                    lock (PageCalls)
                        PageCalls.Add(id);

                    if (!_tracks.TryGetValue(id, out var track))
                        return Json("""{"error":{"DATA_ERROR":"Track not found"},"results":{}}""");

                    JObject data = new()
                    {
                        ["SNG_ID"] = id.ToString(),
                        ["TRACK_TOKEN"] = $"token{id}",
                        ["FALLBACK"] = track.fallback != null ? new JObject { ["SNG_ID"] = track.fallback.ToString() } : new JArray(),
                    };

                    return Json(new JObject { ["error"] = new JArray(), ["results"] = new JObject { ["DATA"] = data } }.ToString());
                }

                throw new InvalidOperationException($"Unexpected request to {uri}");
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
