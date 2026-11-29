using Telegram.Bot.Types.Enums;

namespace StandChillow.Bot;

/// <summary>Что бот делает с входящим текстом.</summary>
internal enum MessageIntent
{
    /// <summary>Ничего: обычная реплика в личке или любое сообщение в группе.</summary>
    Ignore,

    /// <summary>Команда (<c>/start</c>, <c>/menu</c>, …). В группах команды не работают.</summary>
    Command,

    /// <summary>Текст, который бот сам запросил: код из лобби, название комнаты, причина жалобы, ник.</summary>
    AwaitedText,
}

/// <summary>
/// Что считать обращённым к боту. В личке — только команда или текст, который бот
/// сам запросил. В группе — ничего: бот там молчит на команды, упоминания и ответы.
/// </summary>
/// <remarks>
/// <para>
/// Раньше бот отвечал на любой текст в личке («Не понял. Открой меню»), и человек
/// получал ответ даже на случайную реплику. Теперь молчание — правило, а не ошибка:
/// чтобы бот принял текст, он должен его ждать (<c>awaitingText</c>).
/// </para>
/// <para>
/// В группе единственная реакция — распознанная просьба поиграть
/// (<see cref="PlayIntent"/>); она обрабатывается отдельно и сюда не попадает.
/// </para>
/// </remarks>
internal static class BotMessageFilter
{
    /// <summary>Сообщения старше этого возраста считаются старыми и не обрабатываются.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    public static bool IsSupportedChat(ChatType type) =>
        type is ChatType.Private or ChatType.Group or ChatType.Supergroup;

    public static bool IsGroup(ChatType type) =>
        type is ChatType.Group or ChatType.Supergroup;

    public static bool IsStale(DateTime sentUtc, DateTime nowUtc) =>
        AsUtc(nowUtc) - AsUtc(sentUtc) > MaxAge;

    /// <summary>
    /// Разобрать текст. <paramref name="awaitingText"/> — бот ждёт ввод от этого
    /// человека (код из лобби, название комнаты, причина жалобы, ник).
    /// </summary>
    public static MessageIntent Classify(
        string? text, ChatType chatType, bool awaitingText, out string payload)
    {
        payload = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
            return MessageIntent.Ignore;

        // Группа: ни команд, ни упоминаний, ни ответов на сообщения бота.
        if (IsGroup(chatType))
            return MessageIntent.Ignore;

        if (chatType != ChatType.Private)
            return MessageIntent.Ignore;

        var trimmed = text.Trim();

        if (trimmed.StartsWith('/'))
        {
            // «/home/user» — путь, а не команда: в имя комнаты он тоже не годится.
            if (!LooksLikeCommand(trimmed))
                return MessageIntent.Ignore;

            payload = trimmed;
            return MessageIntent.Command;
        }

        if (!awaitingText)
            return MessageIntent.Ignore;

        payload = trimmed;
        return MessageIntent.AwaitedText;
    }

    /// <summary>
    /// Первое слово — команда вида <c>/start</c> или <c>/start@bot</c>. Слэш в
    /// середине (путь, ссылка) командой не считается.
    /// </summary>
    public static bool LooksLikeCommand(string text)
    {
        var token = text.Split(' ', 2)[0];
        if (token.Length < 2 || token[0] != '/')
            return false;

        var at = token.IndexOf('@');
        var name = at < 0 ? token[1..] : token[1..at];
        if (!IsCommandWord(name))
            return false;

        return at < 0 || IsCommandWord(token[(at + 1)..]);
    }

    private static bool IsCommandWord(string value)
    {
        if (value.Length is 0 or > 32)
            return false;
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return false;
        }

        return true;
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
