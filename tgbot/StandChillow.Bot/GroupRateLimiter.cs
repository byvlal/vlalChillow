namespace StandChillow.Bot;

/// <summary>
/// Когда боту можно ответить в группе: пауза на чат, пауза на человека и защита от
/// повтора того же сообщения.
/// </summary>
/// <remarks>
/// <para>
/// Пауза на человека по умолчанию выключена: владелец должен иметь возможность
/// проверить десять фраз подряд и получить десять ответов. От спама защищает другое —
/// на то же самое сообщение второй раз не отвечаем (<see cref="TimeSpan"/> повтора).
/// </para>
/// <para>
/// Пауза на чат — две минуты: напоминание «комнаты создаются в боте» не должно
/// повторяться на каждое «го» в беседе. Заодно двое одновременно спросивших не
/// устроят свалку из одинаковых ответов.
/// </para>
/// </remarks>
internal sealed class GroupRateLimiter
{
    private readonly TimeSpan _chatGap;
    private readonly TimeSpan _userGap;
    private readonly TimeSpan _repeatGap;
    private readonly Dictionary<long, DateTime> _chatAt = new();
    private readonly Dictionary<(long Chat, long User), DateTime> _userAt = new();
    private readonly Dictionary<(long Chat, long User, string Text), DateTime> _saidAt = new();
    private readonly object _gate = new();

    public GroupRateLimiter(TimeSpan chatGap, TimeSpan userGap, TimeSpan repeatGap)
    {
        _chatGap = chatGap;
        _userGap = userGap;
        _repeatGap = repeatGap;
    }

    /// <summary>
    /// Разрешить ответ и запомнить его. Если нельзя — <paramref name="reason"/>
    /// говорит почему, чтобы это попало в журнал, а не осталось загадкой.
    /// </summary>
    public bool TryTake(long chatId, long userId, string text, DateTime nowUtc, out string? reason)
    {
        reason = null;

        lock (_gate)
        {
            if (Waiting(_chatAt, chatId, _chatGap, nowUtc, out var chatWait))
            {
                reason = $"пауза в чате ещё {chatWait.TotalSeconds:0} с";
                return false;
            }

            if (Waiting(_userAt, (chatId, userId), _userGap, nowUtc, out var userWait))
            {
                reason = $"пауза на человека ещё {userWait.TotalSeconds:0} с";
                return false;
            }

            var key = (chatId, userId, Normalize(text));
            if (Waiting(_saidAt, key, _repeatGap, nowUtc, out _))
            {
                reason = "на это сообщение уже отвечал";
                return false;
            }

            _chatAt[chatId] = nowUtc;
            _userAt[(chatId, userId)] = nowUtc;
            _saidAt[key] = nowUtc;

            if (_saidAt.Count > 5000)
                Prune(nowUtc);

            return true;
        }
    }

    /// <summary>Ждём ли ещё: значение есть и с тех пор прошло меньше <paramref name="gap"/>.</summary>
    private static bool Waiting<TKey>(
        Dictionary<TKey, DateTime> map, TKey key, TimeSpan gap, DateTime nowUtc, out TimeSpan left)
        where TKey : notnull
    {
        left = TimeSpan.Zero;

        if (gap <= TimeSpan.Zero || !map.TryGetValue(key, out var at))
            return false;

        var passed = nowUtc - at;
        if (passed >= gap)
            return false;

        left = gap - passed;
        return true;
    }

    /// <summary>«ГО катку» и «го катку» — одно и то же сообщение.</summary>
    private static string Normalize(string text) =>
        string.Join(' ', text.Trim().ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private void Prune(DateTime nowUtc)
    {
        foreach (var (key, at) in _saidAt)
        {
            if (nowUtc - at > _repeatGap)
                _saidAt.Remove(key);
        }

        foreach (var (key, at) in _chatAt)
        {
            if (nowUtc - at > _chatGap)
                _chatAt.Remove(key);
        }

        foreach (var (key, at) in _userAt)
        {
            if (nowUtc - at > _userGap)
                _userAt.Remove(key);
        }
    }
}
