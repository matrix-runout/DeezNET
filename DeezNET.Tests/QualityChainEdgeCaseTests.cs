using System.Net;
using System.Text;
using System.Web;
using DeezNET.Data;
using DeezNET.Exceptions;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Shouldly;

namespace DeezNET.Tests
{
    // the quality chain and the size check where they meet the track fallback, a session refresh and odd answers
    public class QualityChainEdgeCaseTests
    {
        private static Downloader DownloaderFor(ScriptedDeezer deezer)
        {
            HttpClient client = new(deezer);
            return new Downloader(client, new GWApi(client, "arl"), new PublicApi(client));
        }

        private const string NO_RIGHTS = """{"data":[{"errors":[{"code":2002,"message":"Track token has no sufficient rights on requested media"}]}]}""";

        // sizes: bitrates listed with a file; null leaves the FILESIZE fields out
        private static string Page(long id, long? fallback = null, Bitrate[]? sizes = null)
        {
            JObject data = new()
            {
                ["SNG_ID"] = id.ToString(),
                ["TRACK_TOKEN"] = $"token{id}",
                ["FALLBACK"] = fallback != null ? new JObject { ["SNG_ID"] = fallback.ToString() } : new JArray(),
            };

            if (sizes != null)
            {
                foreach (Bitrate bitrate in Enum.GetValues<Bitrate>())
                    data[$"FILESIZE_{bitrate}"] = sizes.Contains(bitrate) ? "4096" : "0";
            }

            return new JObject { ["error"] = new JArray(), ["results"] = new JObject { ["DATA"] = data } }.ToString();
        }

        private static string Source(string path) => $$"""{"data":[{"media":[{"sources":[{"url":"https://cdn.test/{{path}}"}]}]}]}""";

        private static byte[] Encrypt(string trackId, byte[] plain)
        {
            byte[] result = (byte[])plain.Clone();
            for (int block = 0; block * 6144 + 2048 <= plain.Length; block++)
            {
                var cipher = new BufferedBlockCipher(new CbcBlockCipher(new BlowfishEngine()));
                var key = ParameterUtilities.CreateKeyParameter("Blowfish", Encoding.UTF8.GetBytes(Decryption.GenerateBlowfishKey(trackId)));
                cipher.Init(true, new ParametersWithIV(key, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }));
                byte[] chunk = cipher.DoFinal(plain, block * 6144, 2048);
                chunk.CopyTo(result, block * 6144);
            }

            return result;
        }

        // an answer with nothing in it is not the size check finding no file: the request was made
        [Fact]
        public async Task AnEmptyAnswerFromTheMediaEndpointIsNotReportedAsNoListedFile()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Page(1);
            deezer.Media[1] = _ => """{"data":[]}""";

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            deezer.MediaCalls.ShouldBe([(1, "MP3_320")]);
            error.Message.ShouldNotContain("lists no file");
        }

        // With the requested track skipped, the only media requests are its fallback's. An endpoint that rejects them
        // (a license token the refresh does not fix) has to show in the error, or the caller is only told there is no file.
        [Fact]
        public async Task AMediaEndpointThatRejectsEveryRequestIsNotReportedAsNoFile()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Page(1, fallback: 2, sizes: []);
            deezer.Pages[2] = () => Page(2, sizes: [Bitrate.MP3_320]);
            deezer.Media[2] = _ => """{"errors":[{"code":1000,"message":"License token has no sufficient rights"}]}""";

            Exception error = await Should.ThrowAsync<Exception>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320));

            error.Message.ShouldContain("1000");
        }

        // A fallback skipped by the size check must not leave its ID behind as the key's source.
        [Fact]
        public async Task EncryptedAudioBehindASkippedFallbackUsesTheServingTracksKey()
        {
            byte[] plain = new byte[6144 * 2 + 100];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)(1 + i % 250);

            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Page(1, fallback: 2, sizes: [Bitrate.MP3_320]);
            deezer.Pages[2] = () => Page(2, fallback: 3, sizes: []);
            deezer.Pages[3] = () => Page(3, sizes: [Bitrate.MP3_320]);
            deezer.Media[1] = _ => NO_RIGHTS;
            deezer.Media[3] = _ => Source("media/3");
            deezer.Cdn["/media/3"] = Encrypt("3", plain);

            (await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.MP3_320)).ShouldBe(plain);
            deezer.MediaCalls.ShouldBe([(1, "MP3_320"), (3, "MP3_320")]);
        }

        // A fallback asked at FLAC (no source) and skipped at MP3 320 must not make the original's MP3 128 audio
        // use the fallback's key.
        [Fact]
        public async Task TheOriginalAtTheThirdBitrateUsesItsOwnKey()
        {
            byte[] plain = new byte[6144 + 5];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)(1 + i % 250);

            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Page(1, fallback: 2, sizes: [Bitrate.FLAC, Bitrate.MP3_128]);
            deezer.Pages[2] = () => Page(2, sizes: [Bitrate.FLAC]);
            deezer.Media[1] = format => format == "MP3_128" ? Source("media/1") : NO_RIGHTS;
            deezer.Media[2] = _ => NO_RIGHTS;
            deezer.Cdn["/media/1"] = Encrypt("1", plain);

            (await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320)).ShouldBe(plain);
            deezer.MediaCalls.ShouldBe([(1, "FLAC"), (2, "FLAC"), (1, "MP3_128")]);
            deezer.PageCalls.ShouldBe([1, 2]);
        }

        // Fallbacks that point at each other and are all skipped by the size check end the loop.
        [Fact]
        public async Task ACycleOfSkippedFallbacksStops()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Page(1, fallback: 2, sizes: []);
            deezer.Pages[2] = () => Page(2, fallback: 1, sizes: []);

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            deezer.PageCalls.ShouldBe([1, 2]);
            deezer.MediaCalls.ShouldBeEmpty();
        }

        // Skipped fallbacks count towards the limit of three.
        [Fact]
        public async Task ALongChainOfSkippedFallbacksStopsAtTheLimit()
        {
            ScriptedDeezer deezer = new();
            for (int id = 1; id <= 10; id++)
            {
                int captured = id;
                deezer.Pages[id] = () => Page(captured, fallback: captured + 1, sizes: []);
            }

            await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));

            deezer.PageCalls.ShouldBe([1, 2, 3, 4]);
            deezer.MediaCalls.ShouldBeEmpty();
        }

        // The license token is refreshed in the middle of the chain; the track token from the page read at the
        // start is sent again with the new license token and the page is not read again.
        [Fact]
        public async Task ALicenseRefreshBetweenBitratesReusesTheCachedTrackToken()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Page(1);
            bool expired = true;
            deezer.Media[1] = format =>
            {
                if (format == "FLAC")
                    return NO_RIGHTS;

                if (expired)
                {
                    expired = false;
                    return """{"errors":[{"code":1001,"message":"License token expired"}]}""";
                }

                return Source("1");
            };
            deezer.Cdn["/1"] = Encoding.UTF8.GetBytes("audio");

            byte[] audio = await DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320);

            Encoding.UTF8.GetString(audio).ShouldBe("audio");
            deezer.PageCalls.ShouldBe([1]);
            deezer.MediaCalls.ShouldBe([(1, "FLAC"), (1, "MP3_320"), (1, "MP3_320")]);
            deezer.UserDataCalls.ShouldBe(2);
        }

        // Cancelling during the third bitrate's request stops the download.
        [Fact]
        public async Task CancellationAtTheThirdBitratePropagates()
        {
            using CancellationTokenSource cts = new();
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Page(1);
            deezer.Media[1] = format =>
            {
                if (format != "MP3_128")
                    return NO_RIGHTS;

                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            };

            await Should.ThrowAsync<OperationCanceledException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320, cts.Token));
        }

        // A session Deezer rejects while a fallback's page is read during the second bitrate still stops the
        // download. The page failed to load in the first pass too, so it was never cached and is asked for again.
        [Fact]
        public async Task ARejectedSessionAtTheSecondBitratePropagates()
        {
            ScriptedDeezer deezer = new();
            int reads = 0;
            deezer.Pages[1] = () => Page(1, fallback: 2);
            deezer.Pages[2] = () => ++reads == 1
                ? """{"error":{"QUOTA_ERROR":"Quota limit exceeded"},"results":{}}"""
                : """{"error":{"VALID_TOKEN_REQUIRED":"Invalid CSRF token"},"results":{}}""";
            deezer.Media[1] = _ => NO_RIGHTS;

            await Should.ThrowAsync<InvalidARLException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC, Bitrate.MP3_320));
        }

        // Without a fallback bitrate and without FILESIZE fields the requests are the ones made before the change.
        [Fact]
        public async Task WithoutAFallbackBitrateOrListedSizesTheRequestsAreUnchanged()
        {
            ScriptedDeezer deezer = new();
            deezer.Pages[1] = () => Page(1, fallback: 2);
            deezer.Pages[2] = () => Page(2);
            deezer.Media[1] = _ => NO_RIGHTS;
            deezer.Media[2] = _ => NO_RIGHTS;

            NoSourcesAvailableException error = await Should.ThrowAsync<NoSourcesAvailableException>(() => DownloaderFor(deezer).GetRawTrackBytes(1, Bitrate.FLAC));

            deezer.PageCalls.ShouldBe([1, 2]);
            deezer.MediaCalls.ShouldBe([(1, "FLAC"), (2, "FLAC")]);
            error.Message.ShouldBe("Track ID 1 has no available media sources for bitrate FLAC. Deezer returned error 2002: Track token has no sufficient rights on requested media");
        }

        [Theory]
        [InlineData("""{"FILESIZE_FLAC":"00"}""", true)]
        [InlineData("""{"FILESIZE_FLAC":0.0}""", true)]
        [InlineData("""{"FILESIZE_FLAC":" 0"}""", false)]
        [InlineData("""{"FILESIZE_FLAC":"-0"}""", false)]
        [InlineData("""{"FILESIZE_FLAC":"0.0"}""", false)]
        [InlineData("""{"FILESIZE_FLAC":false}""", false)]
        [InlineData("""{"FILESIZE_FLAC":[]}""", false)]
        [InlineData("""{"FILESIZE_FLAC":{}}""", false)]
        [InlineData("""{"FILESIZE_FLAC":"٠"}""", false)]
        [InlineData("""{"filesize_flac":"0"}""", false)]
        public void OddSizesAreRead(string data, bool expected)
        {
            Downloader.HasNoFile(JObject.Parse(data), Bitrate.FLAC).ShouldBe(expected);
        }

        [Theory]
        [InlineData(Bitrate.MP3_320, Bitrate.MP3_320, Bitrate.MP3_128)]
        [InlineData(Bitrate.MP3_128, Bitrate.MP3_128, null)]
        [InlineData(Bitrate.FLAC, Bitrate.FLAC, null)]
        public void AFallbackEqualToTheBitrate(Bitrate tried, Bitrate fallback, Bitrate? expected)
        {
            Downloader.GetNextFallback(tried, fallback).ShouldBe(expected);
        }

        private sealed class ScriptedDeezer : HttpMessageHandler
        {
            public Dictionary<long, Func<string>> Pages { get; } = [];
            public Dictionary<long, Func<string, string>> Media { get; } = [];
            public Dictionary<string, byte[]> Cdn { get; } = [];
            public List<long> PageCalls { get; } = [];
            public List<(long id, string format)> MediaCalls { get; } = [];
            public int UserDataCalls { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Uri uri = request.RequestUri!;

                if (uri.Host == "cdn.test")
                {
                    return Cdn.TryGetValue(uri.AbsolutePath, out byte[]? body)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                        : new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                string requestBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);

                if (uri.Host == "media.deezer.com")
                {
                    JObject media = JObject.Parse(requestBody);
                    long id = long.Parse(media["track_tokens"]![0]!.ToString()["token".Length..]);
                    string format = media["media"]![0]!["formats"]![0]!["format"]!.ToString();
                    MediaCalls.Add((id, format));
                    return Json(Media[id](format));
                }

                string? method = HttpUtility.ParseQueryString(uri.Query)["method"];
                if (method == "deezer.getUserData")
                {
                    UserDataCalls++;
                    return Json("""{"error":[],"results":{"checkForm":"fresh","USER":{"USER_ID":1,"OPTIONS":{"license_token":"license"}}}}""");
                }

                if (method == "deezer.pageTrack")
                {
                    long id = JObject.Parse(requestBody)["SNG_ID"]!.Value<long>();
                    PageCalls.Add(id);
                    return Json(Pages[id]());
                }

                throw new InvalidOperationException($"Unexpected request to {uri}");
            }

            private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
