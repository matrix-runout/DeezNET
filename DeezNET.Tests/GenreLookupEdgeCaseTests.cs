using System.Diagnostics;
using System.Net;
using System.Web;
using Shouldly;

namespace DeezNET.Tests
{
    // edge cases for the genre lookup, and whole tag writes with the public API misbehaving
    public class GenreLookupEdgeCaseTests
    {
        private static Downloader DownloaderFor(HttpMessageHandler handler)
        {
            HttpClient client = new(handler);
            return new Downloader(client, new GWApi(client, "arl") { _apiToken = "t" }, new PublicApi(client));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

        // ---- timeout values ----

        [Fact]
        public async Task ANegativeTimeoutDoesNotFailTheLookup()
        {
            Downloader downloader = DownloaderFor(new Routed(_ => Json("""{"genres":{"data":[{"name":"House"}]}}""")));
            downloader.GenreLookupTimeout = TimeSpan.FromSeconds(-5);

            (await downloader.GetGenres(1)).ShouldBe(["House"]);
        }

        [Fact]
        public async Task TimeSpanMaxValueDoesNotFailTheLookup()
        {
            Downloader downloader = DownloaderFor(new Routed(_ => Json("""{"genres":{"data":[{"name":"House"}]}}""")));
            downloader.GenreLookupTimeout = TimeSpan.MaxValue;

            (await downloader.GetGenres(1)).ShouldBe(["House"]);
        }

        [Fact]
        public async Task InfiniteTimeSpanWaits()
        {
            Downloader downloader = DownloaderFor(new Routed(_ => Json("""{"genres":{"data":[{"name":"House"}]}}""")));
            downloader.GenreLookupTimeout = Timeout.InfiniteTimeSpan;

            (await downloader.GetGenres(1)).ShouldBe(["House"]);
        }

        // ---- cancellation ----

        [Fact]
        public async Task ACancelledCallerSeesOperationCanceledEvenWhenTheLookupFailedAnotherWay()
        {
            using CancellationTokenSource caller = new();
            Downloader downloader = DownloaderFor(new Routed(_ =>
            {
                caller.Cancel();
                throw new HttpRequestException("connection reset");
            }));

            await Should.ThrowAsync<OperationCanceledException>(() => downloader.GetGenres(1, caller.Token));
        }

        [Fact]
        public async Task ACancelledCallerSeesOperationCanceledEvenWhenTheBodyIsNotJson()
        {
            using CancellationTokenSource caller = new();
            Downloader downloader = DownloaderFor(new Routed(_ =>
            {
                caller.Cancel();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>closed</html>") };
            }));

            await Should.ThrowAsync<OperationCanceledException>(() => downloader.GetGenres(1, caller.Token));
        }

        [Fact]
        public async Task AnAlreadyCancelledCallerThrows()
        {
            using CancellationTokenSource caller = new();
            caller.Cancel();
            Downloader downloader = DownloaderFor(new Routed(_ => Json("{}")));

            await Should.ThrowAsync<OperationCanceledException>(() => downloader.GetGenres(1, caller.Token));
        }

        [Fact]
        public async Task TheHttpClientsOwnTimeoutReturnsNoGenresWhenTheLookupTimeoutIsOff()
        {
            HttpClient client = new(new Hung()) { Timeout = TimeSpan.FromMilliseconds(100) };
            Downloader downloader = new(client, new GWApi(client, "arl"), new PublicApi(client)) { GenreLookupTimeout = null };

            (await downloader.GetGenres(1)).ShouldBeNull();
        }

        // ---- body shapes ----

        [Theory]
        [InlineData("")]
        [InlineData("[]")]
        [InlineData("null")]
        [InlineData("{}")]
        [InlineData("""{"error":"closed"}""")]
        [InlineData("""{"error":{"code":"abc"}}""")]
        [InlineData("""{"error":{"code":null}}""")]
        [InlineData("""{"error":true}""")]
        [InlineData("""{"genres":"x"}""")]
        [InlineData("""{"genres":[]}""")]
        [InlineData("""{"genres":{"data":"x"}}""")]
        [InlineData("""{"genres":{"data":[1,2]}}""")]
        [InlineData("""{"genres":{"data":["House"]}}""")]
        [InlineData("""{"genres":null}""")]
        public async Task OddBodiesNeverThrow(string body)
        {
            Downloader downloader = DownloaderFor(new Routed(_ => Json(body)));

            string[]? genres = await downloader.GetGenres(1);
            (genres == null || genres.Length == 0).ShouldBeTrue();
        }

        [Fact]
        public async Task ANullGenreNameIsNotWrittenAsAnEmptyGenre()
        {
            Downloader downloader = DownloaderFor(new Routed(_ => Json("""{"genres":{"data":[{"name":null},{"name":"House"}]}}""")));

            (await downloader.GetGenres(1)).ShouldBe(["House"]);
        }

        [Fact]
        public async Task ASlowBodyIsCutOffAtTheTimeout()
        {
            Downloader downloader = DownloaderFor(new Routed(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NeverEndingStream()) }));
            downloader.GenreLookupTimeout = TimeSpan.FromMilliseconds(200);

            Stopwatch watch = Stopwatch.StartNew();
            (await downloader.GetGenres(1)).ShouldBeNull();
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        }

        // ---- the real seam: a whole tag write with the public API misbehaving ----

        [Theory]
        [InlineData("hang")]
        [InlineData("html")]
        [InlineData("403")]
        [InlineData("oauth")]
        [InlineData("quota")]
        [InlineData("refused")]
        public async Task TheTagWriteSucceedsWithoutGenres(string mode)
        {
            Downloader downloader = DownloaderFor(new Routed(_ => mode switch
            {
                "html" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>closed</html>") },
                "403" => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") },
                "oauth" => Json("""{"error":{"type":"OAuthException","message":"An active access token must be used","code":200}}"""),
                "quota" => Json("""{"error":{"type":"Exception","message":"Quota limit exceeded","code":4}}"""),
                "refused" => throw new HttpRequestException("No connection could be made because the target machine actively refused it."),
                _ => null!
            }, hangPublic: mode == "hang"));
            downloader.GenreLookupTimeout = TimeSpan.FromMilliseconds(200);

            Stopwatch watch = Stopwatch.StartNew();
            byte[] tagged = await downloader.ApplyMetadataToTrackBytes(1, MinimalFlac(), 512, "", CancellationToken.None);
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4));

            using TagLib.File file = TagLib.File.Create(new FileBytesAbstractionForTest(tagged));
            file.Tag.Title.ShouldBe("Song");
            file.Tag.Album.ShouldBe("Album");
            file.Tag.Genres.ShouldBeEmpty();
        }

        [Fact]
        public async Task TheTagWriteKeepsGenresWhenThePublicApiAnswers()
        {
            Downloader downloader = DownloaderFor(new Routed(_ => Json("""{"genres":{"data":[{"name":"House"}]}}""")));

            byte[] tagged = await downloader.ApplyMetadataToTrackBytes(1, MinimalFlac(), 512, "", CancellationToken.None);

            using TagLib.File file = TagLib.File.Create(new FileBytesAbstractionForTest(tagged));
            file.Tag.Genres.ShouldBe(["House"]);
        }

        private static byte[] MinimalFlac()
        {
            // "fLaC" + one last-block STREAMINFO (34 bytes): 44.1 kHz, 2 channels, 16 bits, 0 samples
            byte[] data = new byte[4 + 4 + 34];
            "fLaC"u8.CopyTo(data);
            data[4] = 0x80;
            data[7] = 34;
            data[8] = 0x10; data[9] = 0x00;   // min block size 4096
            data[10] = 0x10; data[11] = 0x00; // max block size 4096
            data[18] = 0x0A; data[19] = 0xC4; data[20] = 0x42; data[21] = 0xF0;
            return data;
        }

        private sealed class FileBytesAbstractionForTest(byte[] bytes) : TagLib.File.IFileAbstraction
        {
            private readonly MemoryStream _stream = new(bytes);
            public string Name => "track.flac";
            public Stream ReadStream => _stream;
            public Stream WriteStream => _stream;
            public void CloseStream(Stream stream) { }
        }

        // GW and CDN answer normally; api.deezer.com is handed to the test
        private sealed class Routed(Func<HttpRequestMessage, HttpResponseMessage> publicApi, bool hangPublic = false) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                // a real handler refuses a request whose token is already cancelled
                cancellationToken.ThrowIfCancellationRequested();

                string host = request.RequestUri!.Host;
                if (host == "api.deezer.com")
                {
                    if (hangPublic)
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    return publicApi(request);
                }

                if (host.Contains("dzcdn"))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                if (host.Contains("musicbrainz"))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") };

                var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
                string body = query["method"] switch
                {
                    "deezer.getUserData" => """{"error":[],"results":{"checkForm":"t","USER":{"USER_ID":1}}}""",
                    "deezer.pageTrack" => """{"error":[],"results":{"DATA":{"ALB_ID":"2","ALB_PICTURE":"abc","SNG_TITLE":"Song","ALB_TITLE":"Album","ARTISTS":[{"ART_NAME":"Artist"}],"PHYSICAL_RELEASE_DATE":"2020-01-01","TRACK_NUMBER":"1","DISK_NUMBER":"1"}}}""",
                    "deezer.pageAlbum" => """{"error":[],"results":{"DATA":{"ARTISTS":[{"ART_NAME":"Artist"}],"PHYSICAL_RELEASE_DATE":"2020-01-01"},"SONGS":{"total":1,"data":[{"DISK_NUMBER":"1"}]}}}""",
                    _ => """{"error":[],"results":{}}"""
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            }
        }

        private sealed class Hung : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
        }

        // headers arrive, the body never ends and never fills
        private sealed class NeverEndingStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
