using StandChillow.LanServer.Config;
using StandChillow.LanServer.Net.Lobby;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Принятые версии клиента: 2.07 и 2.1 встроены и принимаются всегда.
/// </summary>
/// <remarks>
/// Раньше дополнительные версии перечислялись в <c>config.json</c>. Тесты фиксируют, что
/// этого больше нет: версия — часть протокола. Главные инварианты — 2.1 работает без всякой
/// настройки, 2.06 не открывается, а старый блок <c>lan</c> ничего не меняет и не ломает.
/// </remarks>
public sealed class AcceptedClientVersionsTests
{
    private const string Hash207 = "7F8A3CB21BF6C31961C634036D0CFAB6";
    private const string Hash206 = "9C08D5D96080EDBF4720031F88424DC3";
    private const string Hash21Alpha3 = "E623ACF827B70E75E40C2BD55A2AAB66";
    private const string Hash21Alpha2 = "CFB79534874676F3389BF74ABBE2E80E";

    [Fact]
    public void BothSupportedVersions_AreAcceptedWithoutAnyConfig()
    {
        Assert.Equal(ClientVersionMatch.Builtin, LobbyAuth.MatchVersion(Hash207));
        Assert.Equal(ClientVersionMatch.Builtin21, LobbyAuth.MatchVersion(Hash21Alpha3));
        Assert.True(LobbyAuth.IsAcceptedVersionHash(Hash207));
        Assert.True(LobbyAuth.IsAcceptedVersionHash(Hash21Alpha3));
        Assert.True(LobbyAuth.IsClient21(Hash21Alpha3));
        Assert.False(LobbyAuth.IsClient21(Hash207));
    }

    [Fact]
    public void UnsupportedAndBrokenHashes_AreRejected()
    {
        Assert.False(LobbyAuth.IsAcceptedVersionHash(Hash206));
        Assert.False(LobbyAuth.IsAcceptedVersionHash(Hash21Alpha2));
        Assert.Equal(ClientVersionMatch.None, LobbyAuth.MatchVersion(Hash21Alpha2));
        Assert.False(LobbyAuth.IsClient21(Hash21Alpha2));
        Assert.False(LobbyAuth.IsAcceptedVersionHash(""));
        Assert.False(LobbyAuth.IsAcceptedVersionHash(null));
        Assert.False(LobbyAuth.IsAcceptedVersionHash("не-хеш"));
        Assert.False(LobbyAuth.IsAcceptedVersionHash(Hash21Alpha3[..31]));
        Assert.Equal(ClientVersionMatch.None, LobbyAuth.MatchVersion(Hash206));
    }

    [Fact]
    public void LowercaseAndWhitespace_AreNormalized()
    {
        Assert.True(LobbyAuth.IsAcceptedVersionHash(" e623acf827b70e75e40c2bd55a2aab66 "));
        Assert.True(LobbyAuth.IsAcceptedVersionHash(" 7f8a3cb21bf6c31961c634036d0cfab6"));
        Assert.Null(ClientVersionAcceptance.NormalizeHex("E623ACF827B70E75E40C2BD55A2AAB66"[..31]));
        Assert.Null(ClientVersionAcceptance.NormalizeHex("E623ACF827B70E75E40C2BD55A2AAB6Z"));
    }

    [Fact]
    public void BothLobbyJoinGates_UseTheSameSet()
    {
        // Обычный и теневой вход спрашивают версию у одного помощника
        // (LobbySession.HandleJoinRequest / HandleShadowJoinRequest).
        Assert.True(LobbySession.IsJoinVersionAccepted(Request(Hash207)));
        Assert.True(LobbySession.IsJoinVersionAccepted(Request(Hash21Alpha3)));
        Assert.False(LobbySession.IsJoinVersionAccepted(Request(Hash21Alpha2)));
        Assert.False(LobbySession.IsJoinVersionAccepted(Request(Hash206)));
    }

    [Fact]
    public void LegacyLanBlockInConfig_ChangesNothing()
    {
        // Старый config.json: блок lan остался и даже просит 2.06. Сервер его молча
        // принимает, а версии берёт встроенные — 2.1 открыта и без настройки.
        var cfg = ServerConfig.ParseForTests(
            """{ "lan": { "acceptedVersions": [ "2.06" ], "acceptedVersionHashes": [ "E623ACF827B70E75E40C2BD55A2AAB66" ] } }""");
        cfg.Normalize();

        Assert.NotNull(cfg.Lan);
        Assert.False(LobbyAuth.IsAcceptedVersionHash(Hash206));
        Assert.False(LobbyAuth.IsAcceptedVersionHash(Hash21Alpha2));
        Assert.Equal(ClientVersionMatch.None, LobbyAuth.MatchVersion(Hash21Alpha2));
        Assert.False(LobbyAuth.IsClient21(Hash21Alpha2));
        Assert.True(LobbyAuth.IsAcceptedVersionHash(Hash21Alpha3));
        Assert.DoesNotContain(cfg.Issues, i => i.Key.Contains("lan", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Template_HasNoVersionSection()
    {
        Assert.DoesNotContain("\"lan\"", ServerConfig.Template);
        Assert.DoesNotContain("acceptedVersion", ServerConfig.Template);
    }

    private static JoinLobbyRequest Request(string versionHash) =>
        new(versionHash, LobbyAuth.AuthHash, new LobbyProfile { Name = "probe" });
}
