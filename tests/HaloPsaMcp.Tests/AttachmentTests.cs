using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class AttachmentTests {
    private const string HaloUrl = "https://test.halopsa.com";

    private static readonly AppConfig Config = new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HaloPsa = new HaloPsaSettings { Url = HaloUrl, ClientId = "test-client" }
    };

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static AttachmentDownloader Downloader(StubHttpHandler files, long maxBytes = 1024) =>
        new(new SingleHttpClientFactory(new HttpClient(files)), new AttachmentOptions(AttachmentOptions.DefaultHostPatterns, maxBytes));

    [Fact]
    public void Plain_base64_is_wrapped_in_a_data_uri() {
        var upload = AttachmentData.ToUpload(new AttachmentInput("shot.png", "iVBORw0KGgo="), 1024);

        Assert.Equal("data:image/png;base64,iVBORw0KGgo=", upload.DataBase64);
        Assert.Equal("shot.png", upload.FileName);
    }

    [Fact]
    public void A_data_uri_keeps_its_type_and_an_explicit_type_wins() {
        var fromUri = AttachmentData.ToUpload(new AttachmentInput("report", "data:application/pdf;base64,JVBERi0="), 1024);
        var overridden = AttachmentData.ToUpload(new AttachmentInput("notes", "aGk=", "text/markdown"), 1024);

        Assert.Equal("data:application/pdf;base64,JVBERi0=", fromUri.DataBase64);
        Assert.Equal("data:text/markdown;base64,aGk=", overridden.DataBase64);
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("data:text/plain,hello")]
    public void Data_that_is_not_base64_is_refused(string data) =>
        Assert.Throws<ToolInputException>(() => AttachmentData.ToUpload(new AttachmentInput("a.txt", data), 1024));

    [Fact]
    public void Uploads_over_the_size_limit_are_refused() =>
        Assert.Throws<ToolInputException>(() =>
            AttachmentData.ToUpload(new AttachmentInput("big.bin", Convert.ToBase64String(new byte[2048])), 1024));

    [Fact]
    public void Attachment_lists_parse_from_json() {
        var list = AttachmentData.ParseList(JsonElement.Parse("""[{"filename":"a.txt","data":"aGk="}]"""));

        Assert.Equal("a.txt", Assert.Single(list).FileName);
        Assert.Throws<ToolInputException>(() => AttachmentData.ParseList(JsonElement.Parse("""[{"filename":"a.txt"}]""")));
    }

    [Theory]
    [InlineData("https://abc123.haloservicedesk.com/files/a.png", true)]
    [InlineData("https://test.halopsa.com/files/a.png", true)]
    [InlineData("http://abc123.haloservicedesk.com/files/a.png", false)]
    [InlineData("https://abc123.haloservicedesk.com:8443/files/a.png", false)]
    [InlineData("https://user:pw@abc123.haloservicedesk.com/files/a.png", false)]
    [InlineData("https://haloservicedesk.com.attacker.example/a.png", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    public void Download_links_must_be_https_on_an_allowed_host(string link, bool allowed) =>
        Assert.Equal(allowed, Downloader(new StubHttpHandler()).IsAllowed(new Uri(link), HaloUrl));

    [Fact]
    public async Task Downloads_send_no_credentials() {
        var files = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("hi"u8.ToArray()) }
        };

        var file = await Downloader(files).DownloadAsync("https://abc.haloservicedesk.com/f", HaloUrl, CancellationToken.None);

        Assert.Equal("hi"u8.ToArray(), file.Content);
        Assert.Null(files.LastRequest!.Headers.Authorization);
        Assert.False(files.LastRequest.Headers.Contains("Cookie"));
    }

    [Fact]
    public async Task A_link_to_another_host_is_not_fetched() {
        var files = new StubHttpHandler();

        await Assert.ThrowsAsync<ToolInputException>(() =>
            Downloader(files).DownloadAsync("https://internal.example/secret", HaloUrl, CancellationToken.None));

        Assert.Null(files.LastRequest);
    }

    [Fact]
    public async Task Redirects_are_refused() {
        var files = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://169.254.169.254/") } }
        };

        var ex = await Assert.ThrowsAsync<ToolInputException>(() =>
            Downloader(files).DownloadAsync("https://abc.haloservicedesk.com/f", HaloUrl, CancellationToken.None));

        Assert.Contains("redirect", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Files_over_the_size_limit_are_refused_by_length_and_by_content() {
        var declared = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4096]) }
        };
        var streamed = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnsizedContent(new byte[4096]) }
        };

        await Assert.ThrowsAsync<ToolInputException>(() =>
            Downloader(declared).DownloadAsync("https://abc.haloservicedesk.com/f", HaloUrl, CancellationToken.None));
        await Assert.ThrowsAsync<ToolInputException>(() =>
            Downloader(streamed).DownloadAsync("https://abc.haloservicedesk.com/f", HaloUrl, CancellationToken.None));
    }

    [Fact]
    public void Attachment_options_reject_bad_hosts_and_sizes() {
        static AttachmentOptions Parse(string? hosts, string? max) => AttachmentOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                [AttachmentOptions.HostsEnv] = hosts,
                [AttachmentOptions.MaxBytesEnv] = max
            }).Build());

        Assert.Equal(["*.files.example", "cdn.example"], Parse("*.files.example, CDN.example", "2048").HostPatterns);
        Assert.Equal(AttachmentOptions.DefaultHostPatterns, Parse(null, null).HostPatterns);
        Assert.Throws<InvalidOperationException>(() => Parse("https://cdn.example", null));
        Assert.Throws<InvalidOperationException>(() => Parse("*", null));
        Assert.Throws<InvalidOperationException>(() => Parse(null, "0"));
    }

    [Fact]
    public void Inline_limits_default_under_the_download_ceiling_and_can_not_exceed_it() {
        static AttachmentOptions Parse(string? max, string? image, string? other) => AttachmentOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                [AttachmentOptions.MaxBytesEnv] = max,
                [AttachmentOptions.InlineImageBytesEnv] = image,
                [AttachmentOptions.InlineBytesEnv] = other
            }).Build());

        var defaults = Parse(null, null, null);
        Assert.Equal(AttachmentOptions.DefaultInlineImageBytes, defaults.InlineImageBytes);
        Assert.Equal(AttachmentOptions.DefaultInlineBytes, defaults.InlineBytes);
        var small = Parse("2048", null, null);
        Assert.Equal(2048, small.InlineImageBytes);
        Assert.Equal(2048, small.InlineBytes);
        Assert.Equal(500, Parse("2048", "500", "100").InlineImageBytes);
        Assert.Throws<InvalidOperationException>(() => Parse("2048", "4096", null));
        Assert.Throws<InvalidOperationException>(() => Parse("2048", null, "4096"));
        Assert.Throws<InvalidOperationException>(() => Parse(null, "0", null));
    }

    [Fact]
    public async Task Download_tool_returns_text_from_the_link_halopsa_gives() {
        var halo = new StubHttpHandler { Responder = _ => Json("""{"id":5,"desc":"notes.txt","link":"https://abc.haloservicedesk.com/x"}""") };
        var files = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("line one", Encoding.UTF8, "text/plain")
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo);

        var result = await HaloPsaMcpTools.HalopsaDownloadAttachment(fixture.Factory, fixture.ContextAccessor, Config, Downloader(files), 5);

        Assert.Equal("/api/Attachment/5", halo.LastRequest!.RequestUri!.AbsolutePath);
        var text = JsonElement.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal("notes.txt", text.GetProperty("filename").GetString());
        Assert.Equal("line one", text.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("photo.png", "image/png", 600, true)]
    [InlineData("photo.png", "image/png", 400, false)]
    [InlineData("archive.zip", "application/zip", 300, true)]
    [InlineData("archive.zip", "application/zip", 200, false)]
    public async Task Download_returns_only_metadata_over_the_inline_limit(string name, string type, int size, bool tooLarge) {
        var halo = new StubHttpHandler { Responder = _ => Json($$"""{"id":5,"desc":"{{name}}","link":"https://abc.haloservicedesk.com/x"}""") };
        var files = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new ByteArrayContent(new byte[size]) { Headers = { ContentType = new(type) } }
            }
        };
        var downloader = new AttachmentDownloader(new SingleHttpClientFactory(new HttpClient(files)),
            new AttachmentOptions(AttachmentOptions.DefaultHostPatterns, 1024, InlineImageBytes: 512, InlineBytes: 256));
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo);

        var result = await HaloPsaMcpTools.HalopsaDownloadAttachment(fixture.Factory, fixture.ContextAccessor, Config, downloader, 5);

        var info = JsonElement.Parse(Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        Assert.Equal(size, info.GetProperty("size").GetInt32());
        Assert.Equal(name, info.GetProperty("filename").GetString());
        if (tooLarge) {
            Assert.Single(result.Content);
            Assert.False(info.GetProperty("inline").GetBoolean());
            Assert.Contains("too large to return inline", info.GetProperty("message").GetString(), StringComparison.Ordinal);
        } else {
            Assert.Equal(2, result.Content.Count);
            Assert.False(info.TryGetProperty("inline", out _));
        }
    }

    [Fact]
    public async Task Download_names_the_file_from_the_attachment_row_when_the_link_has_no_name() {
        var halo = new StubHttpHandler {
            Responder = req => req.RequestUri!.AbsolutePath == "/api/Attachment/5"
                ? Json("""{"link":"https://abc.haloservicedesk.com/x"}""")
                : Json("""{"attachments":[{"id":5,"filename":"a1b2c3.txt","desc":"mcp-test.txt"}]}""")
        };
        var files = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("hi", Encoding.UTF8, "text/plain") }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo);

        var result = await HaloPsaMcpTools.HalopsaDownloadAttachment(fixture.Factory, fixture.ContextAccessor, Config, Downloader(files), 5);

        var text = JsonElement.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal("mcp-test.txt", text.GetProperty("filename").GetString());
        Assert.Contains("one_attachment_id=5", halo.LastRequest!.RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listing_drops_rows_for_other_tickets_and_upload_evicts_the_cached_list() {
        var posts = new List<string>();
        StubHttpHandler halo = null!;
        halo = new StubHttpHandler {
            Responder = req => {
                if (req.Method == HttpMethod.Post) {
                    posts.Add(halo.LastRequestBody!);
                    return Json("""[{"id":31}]""");
                }
                return Json("""{"attachments":[{"id":30,"ticket_id":11,"filename":"a.png"},{"id":99,"ticket_id":12,"filename":"other.png"},{"id":98,"filename":"loose.png"}]}""");
            }
        };
        using var cache = new HaloPsaReadCache(HaloPsaReadCacheTests.Options("entity"), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo, readCache: cache);
        var gets = 0;
        halo.Responder = WrapCounting(halo.Responder!, () => gets++);

        var listed = JsonElement.Parse(await HaloPsaMcpTools.HalopsaListAttachments(fixture.Factory, fixture.ContextAccessor, Config, 11));
        await HaloPsaMcpTools.HalopsaListAttachments(fixture.Factory, fixture.ContextAccessor, Config, 11);
        var uploaded = JsonElement.Parse(await HaloPsaMcpTools.HalopsaUploadAttachment(
            fixture.Factory, fixture.ContextAccessor, Config, AttachmentOptions.Default, 11, "b.txt", "aGk="));
        await HaloPsaMcpTools.HalopsaListAttachments(fixture.Factory, fixture.ContextAccessor, Config, 11);

        Assert.Equal(30, Assert.Single(listed.GetProperty("attachments").EnumerateArray()).GetProperty("id").GetInt32());
        Assert.Equal(2, listed.GetProperty("dropped_by_recheck").GetInt32());
        Assert.Equal(31, uploaded.GetProperty("attachment_id").GetInt32());
        var file = JsonElement.Parse(Assert.Single(posts))[0];
        Assert.Equal("data:text/plain;base64,aGk=", file.GetProperty("data_base64").GetString());
        Assert.Equal(11, file.GetProperty("ticket_id").GetInt32());
        Assert.False(file.GetProperty("showforusers").GetBoolean());
        Assert.Equal(2, gets);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> WrapCounting(Func<HttpRequestMessage, HttpResponseMessage> inner, Action onGet) =>
        req => {
            if (req.Method == HttpMethod.Get) {
                onGet();
            }
            return inner(req);
        };

    private sealed class UnsizedContent(byte[] bytes) : HttpContent {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length) {
            length = 0;
            return false;
        }
    }
}
