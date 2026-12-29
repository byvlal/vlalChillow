namespace StandChillow.LanServer.Net.Match;

/// <summary>
/// Issue #53: сцена-менеджер <c>GrenadeManager</c> (id=5) и поля его <c>WorldObjectRpc</c>.
/// Бросок (<c>field=1</c>) релеится как раньше; взрыв (<c>field=2</c>) считает мастер-клиент
/// комнаты и присылает серверу — сервер проверяет, что отправитель мастер, и релеит критично
/// остальным INIT-ready. Серверный авто-взрыв и баллистика удалены: у клиента-мастера свои
/// id и тайминги, а дубль с чужим composite-id клиент молча игнорировал.
/// </summary>
public static class MatchGrenadeWire
{
    /// <summary>GrenadeManager scene object id — bootstrap catalog и телефонный gold id=5.</summary>
    public const short GrenadeManagerObjectId = 5;

    /// <summary>WorldObjectRpc <c>field</c> броска (gaa=4 AllViaServer).</summary>
    public const short ThrowField = 1;

    /// <summary>WorldObjectRpc <c>field</c> взрыва (gaa=2 AllCached).</summary>
    public const short ExplodeField = 2;

    public static bool IsExplodeRpc(short objectId, short field) =>
        objectId == GrenadeManagerObjectId && field == ExplodeField;

    /// <summary>field=2 принимается только от текущего мастера (0 — мастера в комнате нет).</summary>
    public static bool AcceptsExplode(byte senderActorNr, byte masterActorNr) =>
        masterActorNr != 0 && senderActorNr == masterActorNr;
}
