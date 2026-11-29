using StandChillow.Bot.Contracts;

namespace StandChillow.Bot;

/// <summary>Что делать с комнатой, которую бот увидел в списке.</summary>
internal enum RoomAction
{
    /// <summary>Уже объявлена — молчим.</summary>
    Skip,

    /// <summary>Запомнить молча: комната была до запуска бота или писать некуда.</summary>
    Remember,

    /// <summary>Новая комната — анонс в группы.</summary>
    Announce,
}

/// <summary>
/// Решение по комнате из <c>/api/rooms</c>.
/// </summary>
/// <remarks>
/// <para>
/// Ключ комнаты — номер <b>и</b> время создания. Номер — это слот (1…64), он
/// переиспользуется: комната №1 закрылась, следующая снова получит №1. Раньше бот
/// помнил только номер и молчал про новую комнату в освободившемся слоте — со стороны
/// это выглядело как «я создал комнату, а бот не написал».
/// </para>
/// <para>
/// Первый опрос после запуска только запоминает то, что уже стоит, — иначе перезапуск
/// завалил бы группы старыми комнатами. Дальше каждая новая комната объявляется сразу.
/// </para>
/// </remarks>
internal static class RoomPlan
{
    public static RoomAction Decide(
        RoomSummary room,
        HashSet<(int Number, string Created)> known,
        int chatCount,
        bool firstPoll)
    {
        if (known.Contains(Key(room)))
            return RoomAction.Skip;

        if (firstPoll || chatCount == 0)
            return RoomAction.Remember;

        return RoomAction.Announce;
    }

    /// <summary>Устойчивый ключ комнаты: номер слота плюс момент создания в UTC.</summary>
    public static (int Number, string Created) Key(RoomSummary room) =>
        (room.Number, room.CreatedUtc.ToUniversalTime().ToString("O"));
}
