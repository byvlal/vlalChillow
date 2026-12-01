namespace StandChillow.LanServer.Net.Match.Host;

/// <summary>
/// Routing of <c>field=5</c> WorldObjectRpc in Duel. The packet is <b>always</b> relayed:
/// WeaponDropManager (id=4) sends the weapon pickup on the same field, and the old Duel
/// branch dropped every non-pawn field=5 — the dropped gun stayed on the ground for all
/// other players (report: «подобрал, а у остальных лежит»). 2v2 never filtered the relay;
/// Duel now matches it exactly. Only damage attribution is conditional on the target being
/// a living fighter pawn.
/// </summary>
internal static class DuelPawnDamageRelay
{
    /// <summary>2v2 parity: field=5 is never dropped, whatever the target id is.</summary>
    public static bool Relays(bool isLivingPawn) => true;

    /// <summary>Damage attribution only for living pawns (scene managers are not victims).</summary>
    public static bool AttributesDamage(bool isLivingPawn) => isLivingPawn;
}
