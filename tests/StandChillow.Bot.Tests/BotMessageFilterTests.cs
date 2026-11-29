using StandChillow.Bot;
using Telegram.Bot.Types.Enums;
using Xunit;

namespace StandChillow.Bot.Tests;

/// <summary>
/// Политика ответов: в личке бот молчит на обычный текст и отвечает только на
/// команду или на то, что сам запросил. В группе — молчит на всё.
/// </summary>
public sealed class BotMessageFilterTests
{
    private static MessageIntent Classify(
        string? text, ChatType chat, out string payload, bool awaiting = false) =>
        BotMessageFilter.Classify(text, chat, awaiting, out payload);

    // ── личка ───────────────────────────────────────────────────────────────

    [Fact]
    public void Private_PlainText_IsIgnored()
    {
        Assert.Equal(MessageIntent.Ignore, Classify("привет", ChatType.Private, out var text));
        Assert.Equal(string.Empty, text);
    }

    [Fact]
    public void Private_CodeWithoutWaiting_IsIgnored()
    {
        // Раньше любой текст в личке получал ответ. Теперь код без запроса — молчание.
        Assert.Equal(MessageIntent.Ignore, Classify("123456", ChatType.Private, out _));
    }

    [Fact]
    public void Private_CodeWhileWaiting_IsAwaitedText()
    {
        Assert.Equal(
            MessageIntent.AwaitedText,
            Classify("123456", ChatType.Private, out var text, awaiting: true));
        Assert.Equal("123456", text);
    }

    [Fact]
    public void Private_RoomNameWhileWaiting_IsAwaitedText()
    {
        Assert.Equal(
            MessageIntent.AwaitedText,
            Classify("  Вечерняя катка ", ChatType.Private, out var text, awaiting: true));
        Assert.Equal("Вечерняя катка", text);
    }

    [Fact]
    public void Private_Command_IsCommand()
    {
        Assert.Equal(
            MessageIntent.Command,
            Classify("/start", ChatType.Private, out var text, awaiting: true));
        Assert.Equal("/start", text);
    }

    [Fact]
    public void Private_CommandWithBotSuffix_IsCommand()
    {
        Assert.Equal(
            MessageIntent.Command,
            Classify("/menu@vlalikoffcChillowbot", ChatType.Private, out var text));
        Assert.Equal("/menu@vlalikoffcChillowbot", text);
    }

    [Fact]
    public void Private_SlashPath_IsNotACommand()
    {
        Assert.Equal(
            MessageIntent.Ignore,
            Classify("/home/user", ChatType.Private, out _, awaiting: true));
        Assert.Equal(MessageIntent.Ignore, Classify("//start", ChatType.Private, out _));
    }

    [Fact]
    public void Private_Whitespace_IsIgnored()
    {
        Assert.Equal(MessageIntent.Ignore, Classify("   ", ChatType.Private, out _, awaiting: true));
        Assert.Equal(MessageIntent.Ignore, Classify(null, ChatType.Private, out _, awaiting: true));
    }

    // ── группа ──────────────────────────────────────────────────────────────

    [Fact]
    public void Group_Command_IsIgnored()
    {
        Assert.Equal(MessageIntent.Ignore, Classify("/start", ChatType.Group, out _));
        Assert.Equal(MessageIntent.Ignore, Classify("/menu", ChatType.Supergroup, out _));
    }

    [Fact]
    public void Group_Mention_IsIgnored()
    {
        Assert.Equal(
            MessageIntent.Ignore,
            Classify("@vlalikoffcChillowbot 123456", ChatType.Group, out _));
    }

    [Fact]
    public void Group_Awaiting_DoesNotHelp()
    {
        // Даже если бот ждал ввод, в группе он не отвечает: состояние — про личку.
        Assert.Equal(
            MessageIntent.Ignore,
            Classify("123456", ChatType.Group, out _, awaiting: true));
    }

    [Fact]
    public void Channel_IsIgnored()
    {
        Assert.Equal(MessageIntent.Ignore, Classify("привет", ChatType.Channel, out _));
    }

    // ── служебное ───────────────────────────────────────────────────────────

    [Fact]
    public void LooksLikeCommand_SeesOnlyFirstWord()
    {
        Assert.True(BotMessageFilter.LooksLikeCommand("/start"));
        Assert.True(BotMessageFilter.LooksLikeCommand("/start 123"));
        Assert.True(BotMessageFilter.LooksLikeCommand("/start@bot"));
        Assert.False(BotMessageFilter.LooksLikeCommand("/home/user"));
        Assert.False(BotMessageFilter.LooksLikeCommand("го /start"));
        Assert.False(BotMessageFilter.LooksLikeCommand("/"));
    }

    [Fact]
    public void IsGroup_MatchesGroupsOnly()
    {
        Assert.True(BotMessageFilter.IsGroup(ChatType.Group));
        Assert.True(BotMessageFilter.IsGroup(ChatType.Supergroup));
        Assert.False(BotMessageFilter.IsGroup(ChatType.Private));
        Assert.False(BotMessageFilter.IsGroup(ChatType.Channel));
    }

    [Fact]
    public void Stale_IsOlderThan60Seconds()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.False(BotMessageFilter.IsStale(now.AddSeconds(-59), now));
        Assert.False(BotMessageFilter.IsStale(now.AddSeconds(-60), now));
        Assert.True(BotMessageFilter.IsStale(now.AddSeconds(-61), now));
    }
}
