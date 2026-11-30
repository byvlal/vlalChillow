using System.Text.Json;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Кто такой бот: его <c>@username</c>, чтобы сайт мог дать ссылку <c>t.me/…?start=код</c>.
/// </summary>
/// <remarks>
/// <para>
/// Имя бота сервер сам узнать не может — его знает только бот (через <c>getMe</c>).
/// Поэтому бот присылает имя при первом же обращении к панели, а сервер запоминает его
/// в <c>auth/tgbot/bot.json</c>: перезапуск бота и сервера имя не теряет.
/// </para>
/// <para>
/// Ссылки нет, пока бот не отметился: страница в этом случае показывает кнопку
/// «открой бота в Telegram» без кода, а не выдуманный адрес.
/// </para>
/// </remarks>
public sealed class BotIdentity
{
    private readonly object _gate = new();
    private readonly string _path;
    private string? _username;

    public BotIdentity(string path)
    {
        _path = path;
        Load();
    }

    /// <summary>Имя бота без «@» или <c>null</c>, если он ещё не отметился.</summary>
    public string? Username
    {
        get { lock (_gate) return _username; }
    }

    /// <summary>Запомнить имя бота. Пустое или мусорное — не трогаем прошлое.</summary>
    public void Set(string? username)
    {
        var clean = (username ?? "").Trim().TrimStart('@');
        if (clean.Length == 0 || clean.Length > 64)
            return;

        foreach (var c in clean)
        {
            var ok = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';
            if (!ok)
                return;
        }

        lock (_gate)
        {
            if (string.Equals(_username, clean, StringComparison.Ordinal))
                return;
            _username = clean;
            SaveLocked();
        }

        Console.WriteLine($"[tg] бот отметился: @{clean}");
    }

    /// <summary>
    /// Ссылка на бота с полезной нагрузкой для <c>/start</c>. Нет имени — <c>null</c>.
    /// </summary>
    public string? DeepLink(string? payload)
    {
        var name = Username;
        if (string.IsNullOrEmpty(name))
            return null;

        var link = "https://t.me/" + name;
        if (!string.IsNullOrWhiteSpace(payload))
            link += "?start=" + Uri.EscapeDataString(payload.Trim());
        return link;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
                return;

            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            if (doc.RootElement.TryGetProperty("username", out var value)
                && value.ValueKind == JsonValueKind.String)
                _username = value.GetString();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[tg] WARN не прочитал {_path}: {ex.Message}");
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new { username = _username }));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[tg] WARN не записал {_path}: {ex.Message}");
        }
    }
}
