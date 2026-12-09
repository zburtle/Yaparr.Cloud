using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Yaparr.Cloud;

namespace Yaparr.Cloud.Tests;

public sealed class LogReportTests : ServiceTest
{
    private static readonly Dictionary<string, string> On = new() { ["LogReports"] = "true" };

    private static string NewId() => Guid.NewGuid().ToString("N");

    // As the app sends one (LogReporter in the app's repository).
    private static object Report(string id, string? name = "Sam", string log = "2026-12-09 20:02:11 Yaparr starting", string? comment = null) => new
    {
        format = 1, id, created = DateTimeOffset.UtcNow, app = "desktop", version = "1.80.0", system = "Windows (X64)", name,
        triggers = new[] { "call-ended", "user-report" }, comment, summary = new[] { "call: 12.5 minutes, heard 2 others" }, log,
    };

    private static byte[] Zip(byte[] bytes)
    {
        var packed = new MemoryStream();
        using (var zip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true)) zip.Write(bytes);
        return packed.ToArray();
    }

    private static byte[] Packed(object report) => Zip(JsonSerializer.SerializeToUtf8Bytes(report));

    private static Task<HttpResponseMessage> Post(HttpClient client, byte[] body, string? encoding = "gzip")
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (encoding != null) content.Headers.ContentEncoding.Add(encoding);
        return client.PostAsync("/v1/logs", content);
    }

    private LogReportStore Store => new(Options);

    [Fact]
    public async Task There_is_nowhere_to_send_one_unless_it_is_turned_on()
    {
        var response = await Post(Start(), Packed(Report(NewId())));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(Store.List());
    }

    [Fact]
    public async Task A_report_is_kept_once_with_no_account()
    {
        var client = Start(On);
        var id = NewId();
        Assert.Equal(HttpStatusCode.NoContent, (await Post(client, Packed(Report(id, comment: "choppy")))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(client, Packed(Report(id, comment: "choppy")))).StatusCode);

        var entry = Assert.Single(Store.List());
        Assert.Equal("Sam", entry.Name);
        Assert.Equal("choppy", entry.Comment);
        Assert.Equal(["call-ended", "user-report"], entry.Triggers);
        Assert.Equal("2026-12-09 20:02:11 Yaparr starting", Store.Open(id)!.Value.Report.Log);
    }

    [Theory]
    [InlineData("../../accounts")]
    [InlineData("ABC")]
    [InlineData("")]
    public async Task An_id_that_is_not_the_apps_is_refused(string id)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Start(On), Packed(Report(id)))).StatusCode);
        Assert.Empty(Store.List());
    }

    [Fact]
    public async Task What_is_not_a_report_is_refused()
    {
        var client = Start(On);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(client, Encoding.UTF8.GetBytes("not compressed"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(client, Zip(Encoding.UTF8.GetBytes("not json")))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(client, Zip(Encoding.UTF8.GetBytes("null")))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(client, Packed(Report(NewId())), encoding: null)).StatusCode);
        Assert.Empty(Store.List());
    }

    [Fact]
    public async Task Too_big_is_refused_sent_or_unpacked()
    {
        var client = Start(new() { ["LogReports"] = "true", ["LogReportMaxBytes"] = "2000", ["LogReportMaxUnpackedBytes"] = "10000" });
        var noise = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4000));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post(client, Packed(Report(NewId(), log: noise)))).StatusCode);
        // A small body that unpacks to far more.
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post(client, Packed(Report(NewId(), log: new string('a', 200_000))))).StatusCode);
        Assert.Empty(Store.List());
    }

    [Fact]
    public async Task One_address_may_send_only_so_many_an_hour()
    {
        var client = Start(new() { ["LogReports"] = "true", ["LogReportsPerHour"] = "2" });
        Assert.Equal(HttpStatusCode.NoContent, (await Post(client, Packed(Report(NewId())))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(client, Packed(Report(NewId())))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post(client, Packed(Report(NewId())))).StatusCode);
    }

    [Fact]
    public void Old_reports_go_and_only_so_many_are_held()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var options = new ServiceOptions { DataDirectory = Dir, LogReportMaxCount = 3 };
        var store = new LogReportStore(options, () => now);
        var ids = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            now = now.AddMinutes(1);
            ids.Add(NewId());
            store.Save(new LogReport(1, ids[^1], now, "desktop", "1", "x", null, [], null, [], ""), [1, 2, 3]);
        }
        Assert.Equal([ids[4], ids[3], ids[2]], store.List().Select(e => e.Id));

        now = now.AddDays(options.LogReportKeepDays).AddMinutes(1);
        Assert.Empty(store.List());
        Assert.Empty(Directory.GetFiles(Path.Combine(Dir, "log-reports")));
    }

    // ---- reading them ----

    private async Task<(HttpClient Client, string Cookie)> SignedInAdmin()
    {
        var accounts = new AccountDirectory(Options);
        Assert.True(accounts.Add("boss@example.com", Password));
        var secret = accounts.MakeAdmin("boss@example.com")!;
        var client = Start(On);
        var response = await client.PostAsync("/admin/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "boss@example.com", ["password"] = Password, ["code"] = Totp.Code(secret, Totp.StepOf(DateTimeOffset.UtcNow)),
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return (client, response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
    }

    private static Task<HttpResponseMessage> Get(HttpClient client, string url, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", cookie);
        return client.SendAsync(request);
    }

    [Fact]
    public async Task An_admin_reads_downloads_and_deletes_them_and_nothing_a_sender_wrote_becomes_part_of_the_page()
    {
        var (client, cookie) = await SignedInAdmin();
        var id = NewId();
        await Post(client, Packed(Report(id, name: "<script>x</script>", log: "</pre><img src=x>", comment: "<b>loud</b>")));

        var list = await (await Get(client, "/admin/logs", cookie)).Content.ReadAsStringAsync();
        Assert.Contains($"/admin/logs/view?id={id}", list);
        Assert.DoesNotContain("<script>", list);
        Assert.DoesNotContain("<b>loud", list);

        var one = await (await Get(client, $"/admin/logs/view?id={id}", cookie)).Content.ReadAsStringAsync();
        Assert.Contains("call: 12.5 minutes", one);
        Assert.DoesNotContain("<img", one);
        Assert.DoesNotContain("<script>", one);

        var file = await Get(client, $"/admin/logs/download?id={id}", cookie);
        Assert.Equal("attachment", file.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Contains("</pre><img src=x>", await file.Content.ReadAsStringAsync());

        var csrf = Regex.Match(one, "name=\"csrf\" value=\"([0-9a-f]+)\"").Groups[1].Value;
        var delete = new HttpRequestMessage(HttpMethod.Post, "/admin/logs/delete") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf, ["id"] = id }) };
        delete.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(delete)).StatusCode);
        Assert.Empty(Store.List());
    }

    [Theory]
    [InlineData("/admin/logs")]
    [InlineData("/admin/logs/view?id=0123456789abcdef0123456789abcdef")]
    [InlineData("/admin/logs/download?id=0123456789abcdef0123456789abcdef")]
    public async Task Nobody_else_can_read_them(string url)
    {
        var accounts = new AccountDirectory(Options);
        accounts.Add("boss@example.com", Password);
        accounts.MakeAdmin("boss@example.com");
        var response = await Start(On).GetAsync(url);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin/login", response.Headers.Location!.OriginalString);
    }
}
