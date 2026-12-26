using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Shouldly;

namespace DeezNET.Tests
{
    // what the downloader asks Deezer for when a track is not available at the requested bitrate
    public class QualityChainTests
    {
        private static Downloader DownloaderFor(FakeDeezer deezer)
        {
            HttpClient client = new(deezer);
            return new Downloader(client, new GWApi(client, "arl"), new PublicApi(client));
        }

        [Fact]
        public async Task AFlacDownloadGoesOnToMp3128WhenMp3320IsUnavailableToo()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, Bitrate.MP3_128);

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("1 MP3_128");
            deezer.MediaCalls.ShouldBe([(1, "FLAC"), (1, "MP3_320"), (1, "MP3_128")]);
        }

        [Fact]
        public async Task AFlacDownloadStopsAtMp3320WhenItIsAvailable()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, Bitrate.MP3_320, Bitrate.MP3_128);

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("1 MP3_320");
        }

        [Fact]
        public async Task WithoutAFallbackBitrateNothingLowerIsTried()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, Bitrate.MP3_128);

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC));

            deezer.MediaCalls.ShouldBe([(1, "FLAC")]);
        }

        [Fact]
        public async Task ATrackWithNothingAtAnyBitrateReportsTheLastOneTried()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1);

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            error.Message.ShouldContain("Track ID 1 ");
            error.Message.ShouldContain("MP3_128");
            deezer.MediaCalls.Count.ShouldBe(3);
        }

        [Fact]
        public async Task AnMp3128DownloadThatFallsBackUpDoesNotComeBackDown()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1);

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_128, Bitrate.MP3_320));

            deezer.MediaCalls.ShouldBe([(1, "MP3_128"), (1, "MP3_320")]);
        }

        [Fact]
        public async Task TheChainFollowsTheTracksFallbackAtEachBitrate()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, fallback: 2);
            deezer.AddTrack(2, Bitrate.MP3_128);

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("2 MP3_128");
        }

        [Fact]
        public async Task ABitrateDeezerListsNoFileForIsNotRequested()
        {
            FakeDeezer deezer = new() { ListSizes = true };
            deezer.AddTrack(1, Bitrate.MP3_128);

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("1 MP3_128");
            deezer.MediaCalls.ShouldBe([(1, "MP3_128")]);
        }

        [Fact]
        public async Task AListedFileIsRequested()
        {
            FakeDeezer deezer = new() { ListSizes = true };
            deezer.AddTrack(1, Bitrate.FLAC);

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC);

            Encoding.UTF8.GetString(audio).ShouldBe("1 FLAC");
        }

        [Fact]
        public async Task ATrackWithNoListedFileStillFollowsItsFallback()
        {
            FakeDeezer deezer = new() { ListSizes = true };
            deezer.AddTrack(1, fallback: 2);
            deezer.AddTrack(2, fallback: 3);
            deezer.AddTrack(3, Bitrate.FLAC);

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC);

            Encoding.UTF8.GetString(audio).ShouldBe("3 FLAC");
            deezer.MediaCalls.ShouldBe([(3, "FLAC")]);
        }

        [Fact]
        public async Task ATrackWithNoListedFileSaysSo()
        {
            FakeDeezer deezer = new() { ListSizes = true };
            deezer.AddTrack(1);

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC));

            error.Message.ShouldContain("Track ID 1 ");
            error.Message.ShouldContain("lists no file");
            deezer.MediaCalls.ShouldBeEmpty();
        }

        [Theory]
        [InlineData(Bitrate.FLAC, Bitrate.MP3_320, Bitrate.MP3_128)]
        [InlineData(Bitrate.FLAC, Bitrate.MP3_128, null)]
        [InlineData(Bitrate.MP3_320, Bitrate.MP3_128, null)]
        [InlineData(Bitrate.MP3_128, Bitrate.MP3_320, null)]
        [InlineData(Bitrate.MP3_320, Bitrate.FLAC, null)]
        public void OnlyBitratesBelowTheFallbackFollowIt(Bitrate tried, Bitrate fallback, Bitrate? expected)
        {
            Downloader.GetNextFallback(tried, fallback).ShouldBe(expected);
        }

        [Theory]
        [InlineData("""{"FILESIZE_FLAC":"0"}""", true)]
        [InlineData("""{"FILESIZE_FLAC":0}""", true)]
        [InlineData("""{"FILESIZE_FLAC":"31337"}""", false)]
        [InlineData("""{"FILESIZE_FLAC":""}""", false)]
        [InlineData("""{"FILESIZE_FLAC":null}""", false)]
        [InlineData("""{"FILESIZE_FLAC":"unknown"}""", false)]
        [InlineData("""{"FILESIZE_MP3_320":"0"}""", false)]
        [InlineData("""{}""", false)]
        public void OnlyAListedSizeOfZeroMeansNoFile(string data, bool expected)
        {
            Downloader.HasNoFile(JObject.Parse(data), Bitrate.FLAC).ShouldBe(expected);
        }

        [Fact]
        public async Task ACdnRefusalBelowTheRequestedBitrateGoesOnToTheNextOne()
        {
            FakeDeezer deezer = new() { ListSizes = true };
            deezer.AddTrack(1, Bitrate.MP3_320, Bitrate.MP3_128);
            deezer.RefusedByCdn.Add("1/MP3_320");

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("1 MP3_128");
            deezer.MediaCalls.ShouldBe([(1, "MP3_320"), (1, "MP3_128")]);
        }

        [Fact]
        public async Task ACdnRefusalAtTheRequestedBitrateIsStillAnError()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, Bitrate.FLAC, Bitrate.MP3_320);
            deezer.RefusedByCdn.Add("1/FLAC");

            APIException error = await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            error.Message.ShouldContain("403");
            deezer.MediaCalls.ShouldBe([(1, "FLAC")]);
        }

        [Fact]
        public async Task ACdnRefusalAtTheLastBitrateReportsTheCdnError()
        {
            FakeDeezer deezer = new();
            deezer.AddTrack(1, Bitrate.MP3_128);
            deezer.RefusedByCdn.Add("1/MP3_128");

            APIException error = await Should.ThrowAsync<APIException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            error.Message.ShouldContain("MP3_128");
        }

        [Fact]
        public async Task AReplacementDeezerRefusesIsNamedWhenTheTrackItselfHasNoFile()
        {
            FakeDeezer deezer = new() { ListSizes = true };
            deezer.AddTrack(1, 2);
            deezer.AddTrack(2, Bitrate.FLAC);
            deezer.NoRights.Add((2, "FLAC"));

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC));

            error.Message.ShouldContain("Deezer lists no file for it at this bitrate.");
            error.Message.ShouldContain("A replacement for it failed: Deezer returned error 2002");
        }

        [Fact]
        public void APageThatIsNotAnObjectSaysNothingAboutTheFile()
        {
            Downloader.HasNoFile(null, Bitrate.FLAC).ShouldBeFalse();
            Downloader.HasNoFile(new JArray(), Bitrate.FLAC).ShouldBeFalse();
        }

        // the gateway, the media endpoint and the CDN; a track's token is "token" followed by its ID, and its audio is
        // its ID followed by the bitrate it was served at
        private sealed class FakeDeezer : HttpMessageHandler
        {
            private readonly Dictionary<long, (Bitrate[] available, long? fallback)> _tracks = [];

            // whether track pages carry FILESIZE fields
            public bool ListSizes { get; init; }

            public List<(long id, string format)> MediaCalls { get; } = [];

            // "id/format" pairs the CDN answers with 403
            public HashSet<string> RefusedByCdn { get; } = [];

            // tracks that list a file at a bitrate but that the media endpoint has no rights to serve
            public HashSet<(long id, string format)> NoRights { get; } = [];

            public void AddTrack(long id, params Bitrate[] available) => _tracks[id] = (available, null);

            public void AddTrack(long id, long fallback) => _tracks[id] = ([], fallback);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Uri uri = request.RequestUri!;

                if (uri.Host == "cdn.test" && RefusedByCdn.Contains(uri.AbsolutePath.TrimStart('/')))
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);

                if (uri.Host == "cdn.test")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{uri.Segments[^2].TrimEnd('/')} {uri.Segments[^1]}") };

                string requestBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

                if (uri.Host == "media.deezer.com")
                {
                    JObject media = JObject.Parse(requestBody);
                    long id = long.Parse(media["track_tokens"]![0]!.ToString()["token".Length..]);
                    string format = media["media"]![0]!["formats"]![0]!["format"]!.ToString();
                    lock (MediaCalls)
                        MediaCalls.Add((id, format));

                    return _tracks[id].available.Any(b => b.ToString() == format) && !NoRights.Contains((id, format))
                        ? Json($$"""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/{{id}}/{{format}}"}]}]}]}""")
                        : Json("""{"data":[{"errors":[{"code":2002,"message":"Track token has no sufficient rights on requested media"}]}]}""");
                }

                string? method = HttpUtility.ParseQueryString(uri.Query)["method"];
                if (method == "deezer.getUserData")
                    return Json("""{"error":[],"results":{"checkForm":"fresh","USER":{"USER_ID":1,"OPTIONS":{"license_token":"license"}}}}""");

                if (method == "deezer.pageTrack")
                {
                    long id = JObject.Parse(requestBody)["SNG_ID"]!.Value<long>();
                    var (available, fallback) = _tracks[id];

                    JObject data = new()
                    {
                        ["SNG_ID"] = id.ToString(),
                        ["TRACK_TOKEN"] = $"token{id}",
                        ["FALLBACK"] = fallback != null ? new JObject { ["SNG_ID"] = fallback.ToString() } : new JArray(),
                    };

                    if (ListSizes)
                    {
                        foreach (Bitrate bitrate in Enum.GetValues<Bitrate>())
                            data[$"FILESIZE_{bitrate}"] = available.Contains(bitrate) ? "4096" : "0";
                    }

                    return Json(new JObject { ["error"] = new JArray(), ["results"] = new JObject { ["DATA"] = data } }.ToString());
                }

                throw new InvalidOperationException($"Unexpected request to {uri}");
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
