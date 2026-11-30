using System.Security.Cryptography;
using System.Text;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Кэш картинок и музыки Fandom: страница больше не ходит на вики из браузера.
/// </summary>
/// <remarks>
/// <para>
/// Зачем: под VPN <c>static.wikia.nocookie.net</c> часто не резолвится или режется, и
/// страница оставалась без фонов и музыки — молча, потому что <c>onerror</c> просто
/// удалял картинку. Теперь файл один раз скачивает сервер и отдаёт с диска: игроку не
/// нужен ни Fandom, ни VPN.
/// </para>
/// <para>
/// В репозитории нет ни байта чужих ассетов: файлы живут в <c>cache/art</c> рядом с exe,
/// имя — SHA-256 ссылки. Потолок — <see cref="DiskLimit"/>; старые вытесняются по
/// времени изменения.
/// </para>
/// <para>
/// Fandom не любит залпов: два запроса разом, пауза <see cref="MinGap"/> между ними,
/// на 429/503 — пауза из <c>Retry-After</c> и повтор, всего до трёх попыток.
/// </para>
/// </remarks>
public sealed class ArtCache : IDisposable
{
    /// <summary>Единственный домен, которому мы доверяем.</summary>
    public const string AllowedHost = "static.wikia.nocookie.net";

    /// <summary>Картинки и музыка вики живут только под этим префиксом.</summary>
    private const string AllowedPrefix = "/standoff-2/images/";

    /// <summary>Потолок папки кэша — 512 МБ.</summary>
    public const long DiskLimit = 512L * 1024 * 1024;

    /// <summary>Потолок одного файла: 16 МБ, больше на вики нет ни картинок, ни тем.</summary>
    public const int MaxFileBytes = 16 * 1024 * 1024;

    /// <summary>Сколько попыток на один файл.</summary>
    public const int MaxAttempts = 3;

    /// <summary>Пауза между запросами к CDN: бережём и себя, и Fandom.</summary>
    private static readonly TimeSpan MinGap = TimeSpan.FromMilliseconds(350);

    /// <summary>Дольше этого <c>Retry-After</c> не ждём — лучше отдать 504 и повторить позже.</summary>
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(10);

    private static readonly string[] Extensions =
        { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".mp3", ".ogg", ".mp4", ".svg" };

    private readonly object _gate = new();
    private readonly string _dir;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots = new(2, 2);
    private DateTime _lastRequestUtc = DateTime.MinValue;
    private int _savedSinceTrim;

    public ArtCache(string dir)
    {
        _dir = dir;
        try
        {
            Directory.CreateDirectory(_dir);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[art] WARN не создал {_dir}: {ex.Message}");
        }

        _http = new HttpClient(new SocketsHttpHandler
        {
            // Свои редиректы не нужны: вики отдаёт файл сразу.
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = TimeSpan.FromSeconds(25),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("vlalchillow-panel/1.0 (+site cache)");

        Console.WriteLine($"[art] кэш: {_dir} (лимит {DiskLimit / (1024 * 1024)} МБ)");
    }

    /// <summary>Папка кэша — для логов и админки.</summary>
    public string DirectoryPath => _dir;

    /// <summary>Сколько файлов лежит на диске.</summary>
    public int Count
    {
        get
        {
            try
            {
                return Directory.EnumerateFiles(_dir).Count();
            }
            catch (IOException)
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// Ссылка допустима? Только https, только вики Standoff 2 и только известный тип файла.
    /// </summary>
    public static bool TryParse(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048)
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
            return false;

        if (parsed.Scheme != Uri.UriSchemeHttps)
            return false;

        if (!parsed.Host.Equals(AllowedHost, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!parsed.AbsolutePath.StartsWith(AllowedPrefix, StringComparison.Ordinal))
            return false;

        var ext = Path.GetExtension(NamePartOf(parsed)).ToLowerInvariant();
        if (Array.IndexOf(Extensions, ext) < 0)
            return false;

        uri = parsed;
        return true;
    }

    /// <summary>
    /// Часть адреса с именем файла: у Fandom файл лежит до <c>/revision/…</c>, а хвост
    /// (<c>/scale-to-width-down/640</c>) расширения не содержит.
    /// </summary>
    private static string NamePartOf(Uri uri)
    {
        var path = uri.AbsolutePath;
        var revision = path.IndexOf("/revision/", StringComparison.Ordinal);
        return revision > 0 ? path[..revision] : path;
    }

    /// <summary>Ключ кэша: SHA-256 адреса. Имя файла не содержит ни пробелов, ни кириллицы.</summary>
    public static string KeyOf(string url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();

    /// <summary>Тип содержимого по имени файла в ссылке. Неизвестное — <c>null</c>.</summary>
    public static string? ContentTypeOf(Uri uri)
    {
        var name = NamePartOf(uri);
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".mp3" => "audio/mpeg",
            ".ogg" => "audio/ogg",
            ".mp4" => "video/mp4",
            ".svg" => "image/svg+xml",
            _ => null,
        };
    }

    /// <summary>
    /// Тип по первым байтам файла. Fandom отдаёт WebP даже с именем <c>.png</c>, и
    /// врать в <c>Content-Type</c> нельзя: с <c>nosniff</c> браузер верит заголовку.
    /// </summary>
    public static string? SniffContentType(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
            return "image/jpeg";
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
            return "image/png";
        if (b.Length >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8')
            return "image/gif";
        if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
            && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P')
            return "image/webp";
        if (b.Length >= 4 && b[0] == 'O' && b[1] == 'g' && b[2] == 'g' && b[3] == 'S')
            return "audio/ogg";
        if (b.Length >= 8 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p')
            return "video/mp4";
        if (b.Length >= 3 && b[0] == 'I' && b[1] == 'D' && b[2] == '3')
            return "audio/mpeg";
        if (b.Length >= 2 && b[0] == 0xFF && (b[1] == 0xF3 || b[1] == 0xFB || b[1] == 0xF2))
            return "audio/mpeg";

        // SVG — текст: смотрим начало без BOM и пустых строк.
        var head = Encoding.UTF8.GetString(b.Length > 512 ? b[..512] : b).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || (head.StartsWith("<?xml", StringComparison.Ordinal) && head.Contains("<svg")))
            return "image/svg+xml";

        return null;
    }

    /// <summary>Взять файл с диска. Нет или не читается — <c>false</c>.</summary>
    public bool TryRead(string url, out ArtItem item)    {
        item = null!;
        if (!TryParse(url, out var uri))
            return false;

        var key = KeyOf(uri.ToString());
        var path = Path.Combine(_dir, key);
        try
        {
            if (!File.Exists(path))
                return false;
            var bytes = File.ReadAllBytes(path);
            var type = SniffContentType(bytes) ?? ContentTypeOf(uri) ?? "application/octet-stream";
            item = new ArtItem(key, type, bytes);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Файл из кэша, а если его нет — скачать. Блокирует поток до <paramref name="timeout"/>:
    /// вызывающий — обычный HTTP-обработчик панели, а не асинхронный конвейер.
    /// </summary>
    public ArtItem? GetOrFetch(string url, TimeSpan timeout)
    {
        if (!TryParse(url, out var uri))
            return null;

        if (TryRead(url, out var cached))
            return cached;

        try
        {
            using var cts = new CancellationTokenSource(timeout);
            return GetAsync(uri, KeyOf(uri.ToString()), cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"[art] таймаут: {uri.AbsolutePath}");
            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[art] ошибка {uri.AbsolutePath}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Прогреть кэш: качаем всё, что перечислено в странице. Ошибки не фатальны —
    /// не скачалось сейчас, скачается при первом запросе игрока.
    /// </summary>
    public async Task PrefetchAsync(IReadOnlyList<string> urls, CancellationToken ct = default)
    {
        var missing = new List<Uri>();
        foreach (var url in urls.Distinct(StringComparer.Ordinal))
        {
            if (!TryParse(url, out var uri))
                continue;
            if (File.Exists(Path.Combine(_dir, KeyOf(uri.ToString()))))
                continue;
            missing.Add(uri);
        }

        if (missing.Count == 0)
        {
            Console.WriteLine("[art] прогрев: всё уже на диске");
            return;
        }

        Console.WriteLine($"[art] прогрев: {missing.Count} файлов");
        var done = 0;
        var failed = 0;

        try
        {
            await Parallel.ForEachAsync(
                missing,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                async (uri, token) =>
                {
                    var item = await GetAsync(uri, KeyOf(uri.ToString()), token).ConfigureAwait(false);
                    if (item is null)
                        Interlocked.Increment(ref failed);
                    else
                        Interlocked.Increment(ref done);
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Console.WriteLine($"[art] прогрев готов: {done} скачано, {failed} не вышло");
    }

    private async Task<ArtItem?> GetAsync(Uri uri, string key, CancellationToken ct)
    {
        var type = ContentTypeOf(uri) ?? "application/octet-stream";

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            HttpResponseMessage? response = null;
            try
            {
                await ThrottleAsync(ct).ConfigureAwait(false);
                response = await _http
                    .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                var status = (int)response.StatusCode;
                if (status == 429 || status >= 500)
                {
                    var wait = RetryAfterOf(response) ?? TimeSpan.FromSeconds(attempt * 2);
                    response.Dispose();
                    response = null;
                    if (attempt == MaxAttempts)
                    {
                        Console.WriteLine($"[art] {status}: сдался после {attempt} попыток {uri.AbsolutePath}");
                        return null;
                    }

                    await Task.Delay(wait > MaxRetryAfter ? MaxRetryAfter : wait, ct)
                        .ConfigureAwait(false);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[art] {status}: {uri.AbsolutePath}");
                    return null;
                }

                if (response.Content.Headers.ContentLength > MaxFileBytes)
                {
                    Console.WriteLine($"[art] файл больше {MaxFileBytes / (1024 * 1024)} МБ: {uri.AbsolutePath}");
                    return null;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (bytes.Length == 0 || bytes.Length > MaxFileBytes)
                    return null;

                Save(key, bytes);
                return new ArtItem(key, SniffContentType(bytes) ?? type, bytes);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                if (attempt == MaxAttempts)
                {
                    Console.WriteLine($"[art] сеть: {ex.Message} ({uri.AbsolutePath})");
                    return null;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct).ConfigureAwait(false);
            }
            finally
            {
                response?.Dispose();
                _slots.Release();
            }
        }

        return null;
    }

    /// <summary>Пауза между запросами к CDN: иначе Fandom ответит 429.</summary>
    private async Task ThrottleAsync(CancellationToken ct)
    {
        TimeSpan wait;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var ready = _lastRequestUtc + MinGap;
            wait = ready > now ? ready - now : TimeSpan.Zero;
            _lastRequestUtc = wait > TimeSpan.Zero ? ready : now;
        }

        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, ct).ConfigureAwait(false);
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
            return delta;
        if (retry?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }

    private void Save(string key, byte[] bytes)
    {
        var path = Path.Combine(_dir, key);
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch (IOException ex)
        {
            Console.WriteLine($"[art] не записал {key}: {ex.Message}");
            try { File.Delete(tmp); } catch (IOException) { /* мусор уберёт вытеснение */ }
            return;
        }

        if (Interlocked.Increment(ref _savedSinceTrim) >= 40)
        {
            Interlocked.Exchange(ref _savedSinceTrim, 0);
            Trim();
        }
    }

    /// <summary>Вытеснить старое, если папка выросла больше <see cref="DiskLimit"/>.</summary>
    public void Trim()
    {
        try
        {
            var files = new DirectoryInfo(_dir).GetFiles()
                .Where(f => !f.Name.EndsWith(".tmp", StringComparison.Ordinal))
                .OrderBy(f => f.LastWriteTimeUtc)
                .ToList();

            var total = files.Sum(f => f.Length);
            var removed = 0;
            foreach (var file in files)
            {
                if (total <= DiskLimit)
                    break;
                total -= file.Length;
                try { file.Delete(); removed++; } catch (IOException) { /* занят — в следующий раз */ }
            }

            if (removed > 0)
                Console.WriteLine($"[art] вытеснено {removed} файлов, на диске {total / (1024 * 1024)} МБ");
        }
        catch (IOException ex)
        {
            Console.WriteLine($"[art] вытеснение: {ex.Message}");
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Файл из кэша: ключ, тип и байты.</summary>
public sealed record ArtItem(string Key, string ContentType, byte[] Bytes);
