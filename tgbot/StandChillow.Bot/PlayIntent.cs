using System.Text;

namespace StandChillow.Bot;

/// <summary>
/// Понимает в группе просьбу поиграть: «го катку», «создайте комнату», «кто хочет
/// поиграть», «ищу пати», «ИГРАТЬ ХОЧУ» — регистр, ё, пунктуация и эмодзи не важны.
/// </summary>
/// <remarks>
/// <para>
/// Словарь — <c>PlayIntentData.txt</c> (встроен в сборку). Тот же файл можно
/// положить рядом с базой (<c>data/play-intent.txt</c>) и править без пересборки:
/// битый или отсутствующий файл не ломает бота, он берёт встроенный.
/// </para>
/// <para>
/// Достаточно одного знакомого слова в любом месте сообщения: «создайте», «катка»,
/// «го», «лобби» — уже просьба. Служебные слова из секции <c>[weak]</c> («есть»,
/// «кто», «сейчас») сами по себе не считаются, иначе бот отвечал бы на «сейчас приду»;
/// внутри фраз они работают. Отрицания проверяются первыми: «не хочу играть» не
/// должно срабатывать как «хочу играть».
/// </para>
/// </remarks>
internal sealed class PlayIntent
{
    private const string ResourceName = "StandChillow.Bot.PlayIntentData.txt";
    private const string OverrideFileName = "play-intent.txt";

    /// <summary>Длиннее — уже не реплика, а простыня: не разбираем.</summary>
    private const int MaxTextLength = 2000;

    /// <summary>Хвост после стема: «заруб» + «имся».</summary>
    private const int MaxStemTail = 6;

    private readonly HashSet<string> _words;
    private readonly List<string> _stems;
    private readonly List<string> _phrases;
    private readonly List<string> _negatives;

    private PlayIntent(
        HashSet<string> words, List<string> stems, List<string> phrases, List<string> negatives)
    {
        _words = words;
        _stems = stems;
        _phrases = phrases;
        _negatives = negatives;
    }

    public int WordCount => _words.Count;

    public int PhraseCount => _phrases.Count;

    /// <summary>Встроенный словарь или переопределение из <paramref name="dataDirectory"/>.</summary>
    public static PlayIntent Load(string? dataDirectory, Action<string>? log = null)
    {
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            var path = Path.Combine(dataDirectory, OverrideFileName);
            if (File.Exists(path))
            {
                try
                {
                    return Parse(File.ReadAllText(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                               or ArgumentException)
                {
                    log?.Invoke(
                        $"play-intent: {path} не прочитан ({ex.Message}), беру встроенный");
                }
            }
        }

        using var stream = typeof(PlayIntent).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                "встроенный словарь play-intent.txt не найден в сборке");

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>
    /// Разобрать файл словаря. Секции: <c>[words]</c>, <c>[weak]</c>, <c>[stems]</c>,
    /// <c>[phrases]</c>, <c>[negatives]</c>; <c>#</c> — комментарий.
    /// </summary>
    public static PlayIntent Parse(string text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var stems = new List<string>();
        var phrases = new List<string>();
        var negatives = new List<string>();
        var section = string.Empty;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim().ToLowerInvariant();
                continue;
            }

            var normalized = Normalize(line);
            if (normalized.Length == 0)
                continue;

            switch (section)
            {
                case "words":
                    // В строке может быть несколько слов через пробел — так удобнее править.
                    foreach (var word in normalized.Split(' '))
                        words.Add(word);
                    break;

                case "weak":
                    // Служебные слова («есть», «кто», «сейчас»): сами по себе не просьба,
                    // иначе бот отвечал бы на «сейчас приду». Внутри фраз они работают —
                    // фразы сравниваются как готовые строки, а не по отдельным словам.
                    break;

                case "stems":
                    foreach (var stem in normalized.Split(' '))
                    {
                        if (stem.Length >= 3 && !stems.Contains(stem))
                            stems.Add(stem);
                    }

                    break;

                case "phrases":
                    AddUnique(phrases, normalized);
                    break;

                case "negatives":
                    AddUnique(negatives, normalized);
                    break;
            }
        }

        return new PlayIntent(words, stems, phrases, negatives);
    }

    /// <summary>Это сообщение — просьба поиграть?</summary>
    public bool Matches(string? text) => Matches(text, out _);

    /// <summary>
    /// То же, но ещё и говорит, за что зацепился: слово, стем или фраза. Нужно для
    /// журнала — чтобы «бот молчит» разбиралось по факту, а не на глаз.
    /// </summary>
    public bool Matches(string? text, out string? matched)
    {
        matched = null;

        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
            return false;

        var normalized = Normalize(text);
        if (normalized.Length == 0)
            return false;

        var padded = " " + normalized + " ";

        // «не хочу играть», «хватит играть», «игра престолов» — раньше всех.
        foreach (var negative in _negatives)
        {
            if (padded.Contains(" " + negative + " ", StringComparison.Ordinal))
                return false;
        }

        foreach (var phrase in _phrases)
        {
            if (padded.Contains(" " + phrase + " ", StringComparison.Ordinal))
            {
                matched = phrase;
                return true;
            }
        }

        foreach (var token in normalized.Split(' '))
        {
            if (_words.Contains(token))
            {
                matched = token;
                return true;
            }

            foreach (var stem in _stems)
            {
                // Стем засчитывается и сам по себе: «напарник» — уже просьба.
                if (token.Length >= stem.Length
                    && token.Length <= stem.Length + MaxStemTail
                    && token.StartsWith(stem, StringComparison.Ordinal))
                {
                    matched = stem + "*";
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Нижний регистр, ё → е, всё кроме букв и цифр — пробел.</summary>
    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var builder = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            var c = char.ToLowerInvariant(raw);
            if (c == 'ё')
                c = 'е';

            builder.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }

        return string.Join(
            ' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value))
            list.Add(value);
    }
}
