using System.Net;
using System.Text;
using System.Text.Json;
using StandChillow.LanServer.Net.Match.Kernel;
using StandChillow.LanServer.Web;
using Xunit;
using WebResponse = StandChillow.LanServer.Web.WebResponse;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// <c>/api/art</c>: страница не ходит на Fandom напрямую. Здесь проверяется главное —
/// уже скачанный файл отдаётся с диска без сети, с вечным кэшем и ETag.
/// </summary>
public sealed class ArtProxyTests
{
    private const string PngUrl =
        "https://static.wikia.nocookie.net/standoff-2/images/a/ab/Test.png/revision/latest?cb=1";

    // Сигнатуры хватает, чтобы ArtCache понял тип: байты не обязаны быть полным PNG.
    private static readonly byte[] Png =
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D,
    };

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vlal-art-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Drop(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch { /* тестовый мусор не должен ронять прогон */ }
    }

    private static WebRequestContext Get(
        string path, string query = "", params (string Name, string Value)[] headers)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
            map[name] = value;

        return new WebRequestContext(
            "GET", path, query, Array.Empty<byte>(),
            IPAddress.Parse("203.0.113.5"), map);
    }

    private static string Body(WebResponse response) =>
        Encoding.UTF8.GetString(response.Body);

    private static WebPanelRouter NewRouter(ArtCache? cache) =>
        new(
            new RoomRegistry(),
            () => "<!doctype html>",
            new StatusSnapshotCache(),
            new WebPanelRouterOptions { Art = cache });

    private static string Query(string url) => "u=" + Uri.EscapeDataString(url);

    [Fact]
    public void CachedFileIsServedWithoutNetwork()
    {
        var dir = NewDir();
        try
        {
            Assert.True(ArtCache.TryParse(PngUrl, out var uri));
            var url = uri.ToString();
            File.WriteAllBytes(Path.Combine(dir, ArtCache.KeyOf(url)), Png);

            using var cache = new ArtCache(dir);
            var router = NewRouter(cache);

            var response = router.Route(Get("/api/art", Query(url)));

            Assert.Equal(200, response.Status);
            Assert.Equal("image/png", response.ContentType);
            Assert.Equal(Png, response.Body);

            var cacheControl = Assert.Single(
                response.ExtraHeaders, h => h.Item1 == "Cache-Control").Item2;
            Assert.Contains("immutable", cacheControl);

            var etag = Assert.Single(
                response.ExtraHeaders, h => h.Item1 == "ETag").Item2;

            var again = router.Route(Get(
                "/api/art", Query(url), ("If-None-Match", etag)));

            Assert.Equal(304, again.Status);
            Assert.Empty(again.Body);
        }
        finally
        {
            Drop(dir);
        }
    }

    [Fact]
    public void ForeignHostIsRejectedBeforeAnyRequest()
    {
        var dir = NewDir();
        try
        {
            using var cache = new ArtCache(dir);
            var router = NewRouter(cache);

            var response = router.Route(Get(
                "/api/art",
                Query("https://evil.example/images/standoff-2/images/a.png")));

            Assert.Equal(400, response.Status);
            Assert.Contains("bad_url", Body(response));
        }
        finally
        {
            Drop(dir);
        }
    }

    [Fact]
    public void CacheOffIsServiceUnavailable()
    {
        var router = NewRouter(null);

        var response = router.Route(Get("/api/art", Query(PngUrl)));

        Assert.Equal(503, response.Status);
        Assert.Contains("art_off", Body(response));
    }

    [Fact]
    public void ModesImagesGoThroughTheProxyAndDeathMatchHasNoCalypso()
    {
        var router = NewRouter(null);

        var response = router.Route(Get("/api/modes"));

        Assert.Equal(200, response.Status);
        using var doc = JsonDocument.Parse(response.Body);
        JsonElement? deathMatch = null;
        foreach (var mode in doc.RootElement.GetProperty("modes").EnumerateArray())
        {
            if (mode.GetProperty("id").GetString() == "DeathMatch")
                deathMatch = mode;
        }

        Assert.True(deathMatch.HasValue);
        var dm = deathMatch!.Value;

        var levels = dm.GetProperty("levels")
            .EnumerateArray()
            .Select(x => x.GetString() ?? "")
            .ToList();
        Assert.Contains("Asylum", levels);
        Assert.Contains("Pyramid", levels);
        Assert.DoesNotContain("Calypso", levels);

        var images = dm.GetProperty("levelImages");
        Assert.False(images.TryGetProperty("Calypso", out _));
        Assert.StartsWith(
            "api/art?u=", images.GetProperty("Village").GetString());
        Assert.StartsWith(
            "api/art?u=", dm.GetProperty("image").GetString());
    }

    [Fact]
    public void ExtractArtUrlsScalesImagesAndKeepsAudioAsIs()
    {
        var html =
            "<img src=\"" + PngUrl + "\">" +
            "<img src=\"" + PngUrl + "\">" +
            "<audio src=\"https://static.wikia.nocookie.net/standoff-2/images/a/ab/Track.mp3/revision/latest?cb=2\">";

        var urls = WebPanelRouter.ExtractArtUrls(html);

        Assert.Equal(2, urls.Count);
        Assert.Contains(urls, u => u.Contains("/scale-to-width-down/1280", StringComparison.Ordinal));
        Assert.Contains(urls, u => u.Contains("Track.mp3/revision/latest?cb=2", StringComparison.Ordinal));
        Assert.DoesNotContain(urls, u => u.Contains("Track.mp3/scale-to-width-down", StringComparison.Ordinal));
    }

    [Fact]
    public void ArtProxyUrlIsRelativeAndEscaped()
    {
        var url = WebPanelRouter.ArtProxyUrl(PngUrl);

        Assert.StartsWith("api/art?u=", url);
        Assert.Equal("api/art?u=" + Uri.EscapeDataString(PngUrl), url);
    }
}
