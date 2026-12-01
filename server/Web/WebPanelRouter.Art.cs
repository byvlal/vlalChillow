using System.Text.RegularExpressions;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Раздача картинок и музыки с вики через сервер: <c>GET /api/art?u=&lt;ссылка&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// Страница ссылается на этот маршрут вместо прямых ссылок Fandom, поэтому VPN и
/// блокировки CDN больше не ломают оформление. Файл берётся с диска, при промахе —
/// скачивается (см. <see cref="ArtCache"/>), в кэш-заголовках стоит год и ETag.
/// </para>
/// <para>
/// Разрешён ровно один домен и ровно каталог картинок Standoff 2: иначе панель
/// превратилась бы в открытый прокси.
/// </para>
/// </remarks>
public sealed partial class WebPanelRouter
{
    /// <summary>Путь раздачи.</summary>
    public const string ArtPath = "/api/art";

    /// <summary>
    /// Ссылка для ответов API: браузер не должен ходить на Fandom напрямую.
    /// Относительная — чтобы работала и под префиксом <c>/vlalchillow</c>.
    /// </summary>
    public static string ArtProxyUrl(string url) =>
        ArtPath.TrimStart('/') + "?u=" + Uri.EscapeDataString(url);

    /// <summary>Сколько ждём Fandom на один файл, прежде чем ответить 504.</summary>
    private const int ArtTimeoutSec = 12;

    private static readonly Regex ArtUrlRegex = new(
        @"https://static\.wikia\.nocookie\.net/[^\s""'<>)\\]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Ширина обложек в главном меню сайта — греем ровно её, а не оригинал.</summary>
    private const int PrefetchWidth = 1280;

    /// <summary>
    /// Все ссылки на вики в готовой странице — по ним прогревается кэш при старте.
    /// Порядок сохраняется: в HTML сначала миниатюры тем, потом фоны и музыка.
    /// </summary>
    /// <remarks>
    /// Обложки в меню страница просит уменьшенными (<c>scale-to-width-down/1280</c>), а в
    /// разметке лежит ссылка на оригинал. Греем тот адрес, который реально поедет в
    /// браузер: иначе сервер качал бы трёхмегабайтные исходники, которых никто не увидит.
    /// </remarks>
    public static IReadOnlyList<string> ExtractArtUrls(string html)
    {
        if (string.IsNullOrEmpty(html))
            return Array.Empty<string>();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (Match match in ArtUrlRegex.Matches(html))
        {
            var url = ScaledForPage(match.Value);
            if (seen.Add(url))
                list.Add(url);
        }

        return list;
    }

    /// <summary>Картинку — на ширину меню; музыку и уже уменьшенное не трогаем.</summary>
    private static string ScaledForPage(string url)
    {
        if (!ArtCache.TryParse(url, out var uri))
            return url;
        if (!(ArtCache.ContentTypeOf(uri) ?? "").StartsWith("image/", StringComparison.Ordinal))
            return url;
        if (uri.AbsolutePath.Contains("/scale-to-width-down/", StringComparison.Ordinal))
            return url;

        var at = url.IndexOf("/revision/latest", StringComparison.Ordinal);
        if (at < 0)
            return url;

        const string marker = "/revision/latest";
        return url[..at] + marker + "/scale-to-width-down/" + PrefetchWidth + url[(at + marker.Length)..];
    }

    private WebResponse Art(WebRequestContext request)
    {
        var cache = _options.Art;
        if (cache is null)
            return ApiError(503, "art_off", "кэш картинок выключен");

        var raw = RawQueryValue(request.Query, "u");
        if (string.IsNullOrEmpty(raw))
            return ApiError(400, "bad_url", "нужна ссылка на файл");

        if (!ArtCache.TryParse(raw, out var uri))
            return ApiError(400, "bad_url", "разрешены только файлы Standoff 2 с Fandom");

        var url = uri.ToString();
        var item = cache.GetOrFetch(url, TimeSpan.FromSeconds(ArtTimeoutSec));
        if (item is null)
            return ApiError(502, "upstream_failed",
                "Fandom не ответил — включён VPN или нет сети, повтори позже");

        var etag = "\"" + item.Key + "\"";
        var headers = new List<(string, string)>
        {
            // Файл неизменяемый: имя — хэш ссылки, менять его нечему.
            ("Cache-Control", "public, max-age=31536000, immutable"),
            ("ETag", etag),
        };

        if (request.Headers.TryGetValue("If-None-Match", out var inm)
            && inm is not null
            && inm.Trim().Trim('"').Equals(item.Key, StringComparison.OrdinalIgnoreCase))
        {
            return new WebResponse(304, "text/plain; charset=utf-8", Array.Empty<byte>(), 0, headers);
        }

        return new WebResponse(200, item.ContentType, item.Bytes, 0, headers);
    }

    /// <summary>
    /// Значение из query без замены «+» на пробел: в адресах вики плюс — часть ссылки,
    /// и <see cref="QueryValue"/> испортил бы её.
    /// </summary>
    private static string? RawQueryValue(string? query, string name)
    {
        if (string.IsNullOrEmpty(query))
            return null;

        foreach (var part in query.Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            if (!part[..eq].Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;

            var raw = part[(eq + 1)..];
            try
            {
                return Uri.UnescapeDataString(raw);
            }
            catch
            {
                return raw;
            }
        }

        return null;
    }
}
