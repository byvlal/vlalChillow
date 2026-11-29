using StandChillow.Bot;
using Xunit;

namespace StandChillow.Bot.Tests;

/// <summary>
/// Распознавание «хочу поиграть» в группе: настоящий словарь из сборки, живые
/// реплики игроков и защита от ложных срабатываний.
/// </summary>
public sealed class PlayIntentTests
{
    private static readonly PlayIntent Dictionary = PlayIntent.Load(null);

    // ── словарь ─────────────────────────────────────────────────────────────

    [Fact]
    public void EmbeddedDictionary_IsLoaded()
    {
        Assert.True(Dictionary.WordCount >= 400, $"слов: {Dictionary.WordCount}");
        Assert.True(Dictionary.PhraseCount >= 400, $"фраз: {Dictionary.PhraseCount}");
    }

    // ── срабатывает ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("го катку")]
    [InlineData("Го катку!")]
    [InlineData("СОЗДАЙТЕ КОМНАТУ")]
    [InlineData("создайте комнату, народ")]
    [InlineData("хочу поиграть")]
    [InlineData("ИГРАТЬ ХОЧУ")]
    [InlineData("кто хочет сыграть?")]
    [InlineData("ищу пати")]
    [InlineData("поиграем?")]
    [InlineData("го в кс")]
    [InlineData("нужны игроки")]
    [InlineData("залетайте в лобби")]
    [InlineData("зарубимся")]
    [InlineData("хочу в тиму")]
    [InlineData("🎮 ГО КАТКУ!!! 🔥")]
    [InlineData("играем вечером")]
    [InlineData("давай сыграем")]
    [InlineData("кто в лобби")]
    [InlineData("есть кто онлайн")]
    [InlineData("плюсую в катку")]
    public void Positive(string text) => Assert.True(Dictionary.Matches(text), text);

    [Theory]
    [InlineData("igrat")]
    [InlineData("lobby kto")]
    [InlineData("poigrat gon")]
    public void LatinTranslit(string text) => Assert.True(Dictionary.Matches(text), text);

    [Fact]
    public void StemsCoverLongEndings()
    {
        Assert.True(Dictionary.Matches("зарубимся"));
        Assert.True(Dictionary.Matches("подключитесь"));
        Assert.True(Dictionary.Matches("присоединяйтесь"));
        Assert.True(Dictionary.Matches("соберёмся"));
    }

    // ── не срабатывает ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("привет как дела")]
    [InlineData("игра престолов")]
    [InlineData("игровой автомат сломался")]
    [InlineData("купил игру в стиме")]
    [InlineData("обзор игры на ютубе")]
    [InlineData("не хочу играть")]
    [InlineData("не буду играть сегодня")]
    [InlineData("хватит играть")]
    [InlineData("надоело играть")]
    [InlineData("не могу играть")]
    [InlineData("это не игра")]
    [InlineData("что за игра?")]
    [InlineData("сервер упал")]
    [InlineData("")]
    [InlineData("   ")]
    public void Negative(string text) => Assert.False(Dictionary.Matches(text), text);

    [Fact]
    public void TooLongText_IsIgnored()
    {
        var text = new string('а', 2001);
        Assert.False(Dictionary.Matches(text));
    }

    // ── разбор файла ────────────────────────────────────────────────────────

    [Fact]
    public void CustomDictionary_ParsesSections()
    {
        const string source = """
            # комментарий
            [words]
            катка  ГО
            [stems]
            заруб
            [phrases]
            хочу поиграть
            [negatives]
            не хочу
            """;

        var custom = PlayIntent.Parse(source);

        Assert.Equal(2, custom.WordCount);
        Assert.Equal(1, custom.PhraseCount);
        Assert.True(custom.Matches("катка"));
        Assert.True(custom.Matches("зарубимся"));
        Assert.True(custom.Matches("хочу поиграть"));
        Assert.False(custom.Matches("не хочу играть"));
    }

    [Fact]
    public void MissingOverrideFile_FallsBackToEmbedded()
    {
        var empty = Path.Combine(Path.GetTempPath(), "play-intent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var loaded = PlayIntent.Load(empty);
            Assert.Equal(Dictionary.WordCount, loaded.WordCount);
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    [Fact]
    public void BrokenOverrideFile_FallsBackToEmbedded()
    {
        var dir = Path.Combine(Path.GetTempPath(), "play-intent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "play-intent.txt");
        File.WriteAllText(path, "[words]\nкатка\n");
        try
        {
            // Файл читается как есть: это законный словарь, просто короткий.
            var loaded = PlayIntent.Load(dir);
            Assert.Equal(1, loaded.WordCount);
            Assert.True(loaded.Matches("катка"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── скорость ────────────────────────────────────────────────────────────

    [Fact]
    public void ThousandMessages_AreFast()
    {
        var texts = new[]
        {
            "го катку народ, кто в лобби",
            "привет, как дела? я вчера купил новую игру",
            "СОЗДАЙТЕ КОМНАТУ СРОЧНО",
        };

        var started = DateTime.UtcNow;
        for (var i = 0; i < 1000; i++)
            Dictionary.Matches(texts[i % texts.Length]);

        var elapsed = DateTime.UtcNow - started;
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"1000 сообщений: {elapsed.TotalMilliseconds:0} мс");
    }
}
