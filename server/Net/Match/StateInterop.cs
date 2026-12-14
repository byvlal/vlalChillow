using System.Buffers.Binary;

namespace StandChillow.LanServer.Net.Match;

/// <summary>
/// Серверный мост <c>WorldObjectState</c> (opcode 204) между клиентами 2.1 и 2.07.
/// <para>
/// Разбор и идентификация формата — <c>docs/PROTOCOL_STATE.md</c> §3–§6 и
/// <c>tools/state-map/tail.py</c> (грамматика проверена на 4 525 живых кадрах: 676 у 2.1,
/// 204 у 2.07, 3 645 у старой семьи). До якоря позы <c>4B &lt;actor&gt; 01 F1 AA 03</c>
/// раскладка у поколений совпадает, поэтому голова копируется байт-в-байт: никакой
/// реконструкции float-ов и никаких округлений. После якоря хвост снаряжения у 2.1 и 2.07
/// сериализуется по-разному (prefix/tag/трейлер), и наивная замена тегов даёт 0/676 валидных
/// кадров — его надо пересобирать.
/// </para>
/// <para>
/// Грамматика хвоста (<c>cur</c> — предмет в руках, элементы — запас):
/// <code>
/// 2.1 : "80 01" cur:u8 (02 00 id:u8)* trail21
/// 2.07: "00"    cur:u8 (03 00 id:u8)* trail207
/// </code>
/// Формы трейлера и их счётчики по капчам — <see cref="TrailForm"/> и таблица моста в
/// <see cref="TryBuildTrail"/>. Всё, что не разложилось РОВНО до конца буфера, — «не смог»:
/// такие кадры не транслируются и не отправляются чужому поколению (его клиент ждёт свой
/// трейлер и на чужом может получить out-of-range weaponType, Issue #24).
/// </para>
/// <para>
/// Метод не бросает: любой выход за границы/мусор → <c>false</c>. Счётчик
/// <see cref="FallbackTrailCount"/> растёт, когда у формы трейлера нет парной формы у
/// получателя и уходит каноническая пустая (смысл полей не выдумывается).
/// </para>
/// </summary>
public static class StateInterop
{
    /// <summary>Якорь конца блока позы: <c>4B &lt;actorNr 1..7&gt; 01 F1 AA 03</c>.</summary>
    private const byte AnchorLead = 0x4B;
    private const byte AnchorTail0 = 0x01;
    private const byte AnchorTail1 = 0xF1;
    private const byte AnchorTail2 = 0xAA;
    private const byte AnchorTail3 = 0x03;
    private const int AnchorLength = 6;

    private const byte ItemTag21 = 0x02;
    private const byte ItemTag207 = 0x03;

    /// <summary>
    /// Маркер конца 2.07-трейлера <c>05 66</c>. В живых капчах 200/204 кадров — <c>66</c>,
    /// 4 кадра (обе rx/tx-пары 13:34:47.063 и 13:34:49.069) — <c>65</c>. У 2.1 поля под этот
    /// байт нет, поэтому при 2.07 → 2.1 он теряется, а мост «вверх» всегда ставит канонический
    /// <c>66</c> (доминирующее значение, 98 % кадров).
    /// </summary>
    private const byte Marker207 = 0x66;

    /// <summary>Пустой 2.07-трейлер: <c>00 | 05 66 | 00×8</c>, 11 B.</summary>
    private const int Empty207Length = 11;

    /// <summary>Полный 2.1-трейлер, 18 B.</summary>
    private const int Full18Length = 18;

    /// <summary>Полный 2.07-трейлер, 27 B.</summary>
    private const int Full207Length = 27;

    /// <summary>Минимальная длина хвоста от конца якоря для каждой грамматики.</summary>
    public const int MinTail21 = 2 + 1 + 1;      // prefix + cur + пустой трейлер "00"
    public const int MinTail207 = 1 + 1 + Empty207Length;

    /// <summary>
    /// Сколько раз форма трейлера оказалась без парной формы у получателя и была заменена
    /// канонической пустой. Для лога в <c>HandleWorldObjectStateRelay</c>: это не ошибка
    /// протокола, а «эту подзапись мы не умеем переносить».
    /// </summary>
    public static long FallbackTrailCount => Interlocked.Read(ref _fallbackTrails);

    private static long _fallbackTrails;

    /// <summary>Формы трейлера из <c>docs/PROTOCOL_STATE.md</c> §6.</summary>
    private enum TrailForm
    {
        /// <summary>2.1 <c>00</c> (1 B, 2 кадра).</summary>
        Empty1,
        /// <summary>2.1/старая <c>00 00</c> (2 B, 118 кадров).</summary>
        Empty2,
        /// <summary>2.1 <c>00 00 A:u16 B:u16 kind:u8 f32a 02 f32b 00 00</c> (18 B, 502).</summary>
        Full18,
        /// <summary>2.1 то же + <c>01 x:u8 f32c 00 00</c> (24 B, 4).</summary>
        Full24,
        /// <summary>2.1 <c>04 00 00 00 00 00 00</c> (7 B, 30).</summary>
        N04,
        /// <summary>2.1 <c>02 00 00 00 00 00 00</c> (7 B, в рабочих капчах 0, у «old» 41).</summary>
        N02,
        /// <summary>2.1 <c>01 f32 00 00</c> (7 B, 18).</summary>
        OneF32,
        /// <summary>2.1 <c>01 x:u8 f32 00 00</c> (8 B, в рабочих капчах 0, у «old» 37).</summary>
        OneU8F32,
        /// <summary>2.1 <c>01 f32 01 x:u8 f32 00 00</c> (13 B, 2).</summary>
        TwoF32,
        /// <summary>2.07 <c>00 05 65|66 00×8</c> (11 B, 20).</summary>
        M11,
        /// <summary>2.07 <c>00 00 A:u16 B:u16 kind:u8 f32a 02 00×5 05 65|66 00×8</c> (27 B, 184).</summary>
        M27,
    }

    /// <summary>Разобранный хвост после якоря (сам якорь и голова в структуру не входят).</summary>
    private readonly record struct TailInfo(
        byte Current,
        byte[] ItemIds,
        TrailForm Form,
        ushort A,
        ushort B,
        byte Kind,
        float F32A);

    /// <summary>
    /// Переводит сырой пакет (обёртка + objectId + тело + якорь + хвост) под другое поколение.
    /// <para>
    /// При равных поколениях возвращает <c>false</c> — вызывающий релеит исходный массив как
    /// есть (passthrough, <see cref="SelectForRelay"/>). <paramref name="translated"/> при
    /// <c>false</c> — пустой массив, а не <c>null</c>.
    /// </para>
    /// </summary>
    /// <param name="raw">Пакет целиком, как он пришёл в релей (заголовок + тело).</param>
    /// <param name="fromClient21">Отправитель — клиент 2.1.</param>
    /// <param name="toClient21">Получатель — клиент 2.1.</param>
    public static bool TryTranslate(
        ReadOnlySpan<byte> raw,
        bool fromClient21,
        bool toClient21,
        out byte[] translated)
    {
        translated = Array.Empty<byte>();
        if (fromClient21 == toClient21)
            return false;
        if (raw.Length < AnchorLength + MinTail21)
            return false;

        // Якорь ищем так же, как tail.py: первый `4B <1..7> 01 F1 AA 03`. Если из такого
        // кандидата хвост не сошёлся до конца, пробуем следующий (в теле могут случайно
        // встретиться те же 6 байт, а грамматика хвоста строгая).
        for (var anchor = 0; anchor + AnchorLength <= raw.Length; anchor++)
        {
            if (!IsAnchorAt(raw, anchor))
                continue;
            var tail = raw[(anchor + AnchorLength)..];
            if (!TryParseTail(tail, fromClient21, out var info))
                continue;

            var head = raw[..(anchor + AnchorLength)];
            if (!TryBuildTrail(info, toClient21, out var trail))
                continue;

            if (UsesCanonicalFallback(info.Form))
                Interlocked.Increment(ref _fallbackTrails);

            translated = Assemble(head, info, toClient21, trail);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Что релеить конкретному получателю: при совпадении поколений — <b>тот же самый</b>
    /// массив (passthrough, байт-в-байт), иначе пересобранный хвост. <c>null</c> — кадр не
    /// разобрался, чужому поколению его отправлять нельзя.
    /// </summary>
    public static byte[]? SelectForRelay(byte[] raw, bool senderIs21, bool recipientIs21)
    {
        if (senderIs21 == recipientIs21)
            return raw;
        return TryTranslate(raw, senderIs21, recipientIs21, out var translated)
            ? translated
            : null;
    }

    private static bool IsAnchorAt(ReadOnlySpan<byte> raw, int anchor)
    {
        if (raw[anchor] != AnchorLead)
            return false;
        var actor = raw[anchor + 1];
        return actor is >= 1 and <= 7
            && raw[anchor + 2] == AnchorTail0
            && raw[anchor + 3] == AnchorTail1
            && raw[anchor + 4] == AnchorTail2
            && raw[anchor + 5] == AnchorTail3;
    }

    private static bool TryParseTail(ReadOnlySpan<byte> tail, bool client21, out TailInfo info)
    {
        info = default;
        int index;
        if (client21)
        {
            // 2.1: префикс 80 01, cur на 2, элементы с 3.
            if (tail.Length < MinTail21 || tail[0] != 0x80 || tail[1] != 0x01)
                return false;
            index = 2;
        }
        else
        {
            // 2.07: prefix 00, cur на 1, элементы с 2. Пустой список сразу переходит в m11.
            if (tail.Length < MinTail207 || tail[0] != 0x00)
                return false;
            index = 1;
        }

        var current = tail[index++];
        var itemTag = client21 ? ItemTag21 : ItemTag207;
        var ids = new List<byte>();
        while (index + 3 <= tail.Length && tail[index] == itemTag && tail[index + 1] == 0x00)
        {
            ids.Add(tail[index + 2]);
            index += 3;
        }

        var trail = tail[index..];
        if (!(client21
                ? TryClassify21(trail, out var form, out var a, out var b, out var kind, out var f32a)
                : TryClassify207(trail, out form, out a, out b, out kind, out f32a)))
            return false;

        info = new TailInfo(current, ids.ToArray(), form, a, b, kind, f32a);
        return true;
    }

    private static bool TryClassify21(
        ReadOnlySpan<byte> trail,
        out TrailForm form,
        out ushort a,
        out ushort b,
        out byte kind,
        out float f32a)
    {
        form = default;
        a = b = 0;
        kind = 0;
        f32a = 0f;

        switch (trail.Length)
        {
            case 1 when trail[0] == 0x00:
                form = TrailForm.Empty1;
                return true;
            case 2 when trail[0] == 0x00 && trail[1] == 0x00:
                form = TrailForm.Empty2;
                return true;
            case 7 when (trail[0] == 0x02 || trail[0] == 0x04) && AllZero(trail[1..]):
                form = trail[0] == 0x02 ? TrailForm.N02 : TrailForm.N04;
                return true;
            case 7 when trail[0] == 0x01 && trail[5] == 0x00 && trail[6] == 0x00:
                form = TrailForm.OneF32;
                return true;
            case 8 when trail[0] == 0x01 && trail[6] == 0x00 && trail[7] == 0x00:
                form = TrailForm.OneU8F32;
                return true;
            case 13 when trail[0] == 0x01 && trail[5] == 0x01
                           && trail[11] == 0x00 && trail[12] == 0x00:
                form = TrailForm.TwoF32;
                return true;
            case Full18Length when trail[0] == 0x00 && trail[1] == 0x00
                                   && trail[11] == 0x02
                                   && trail[16] == 0x00 && trail[17] == 0x00:
                form = TrailForm.Full18;
                ReadFullFields(trail, out a, out b, out kind, out f32a);
                return true;
            case 24 when trail[0] == 0x00 && trail[1] == 0x00
                         && trail[11] == 0x02 && trail[16] == 0x01
                         && trail[22] == 0x00 && trail[23] == 0x00:
                form = TrailForm.Full24;
                ReadFullFields(trail, out a, out b, out kind, out f32a);
                return true;
            default:
                return false;
        }
    }

    private static bool TryClassify207(
        ReadOnlySpan<byte> trail,
        out TrailForm form,
        out ushort a,
        out ushort b,
        out byte kind,
        out float f32a)
    {
        form = default;
        a = b = 0;
        kind = 0;
        f32a = 0f;

        if (trail.Length == Empty207Length
            && trail[0] == 0x00 && trail[1] == 0x05
            && trail[2] is 0x65 or 0x66
            && AllZero(trail[3..]))
        {
            form = TrailForm.M11;
            return true;
        }

        if (trail.Length == Full207Length
            && trail[0] == 0x00 && trail[1] == 0x00
            && trail[11] == 0x02
            && AllZero(trail[12..17])
            && trail[17] == 0x05 && trail[18] is 0x65 or 0x66
            && AllZero(trail[19..]))
        {
            form = TrailForm.M27;
            ReadFullFields(trail, out a, out b, out kind, out f32a);
            return true;
        }

        return false;
    }

    /// <summary>Общий для full18/full24/m27 блок <c>A B kind f32a</c> — смещения одинаковые.</summary>
    private static void ReadFullFields(
        ReadOnlySpan<byte> trail, out ushort a, out ushort b, out byte kind, out float f32a)
    {
        a = BinaryPrimitives.ReadUInt16LittleEndian(trail[2..]);
        b = BinaryPrimitives.ReadUInt16LittleEndian(trail[4..]);
        kind = trail[6];
        f32a = BinaryPrimitives.ReadSingleLittleEndian(trail[7..]);
    }

    /// <summary>
    /// Пересборка трейлера под получателя. Пары (см. §6):
    /// <list type="bullet">
    /// <item>full18 ↔ m27: <c>A B kind f32a</c> переносятся, <c>f32b</c> не переносится
    /// (у 2.07 на его месте <c>00×5</c> + <c>05 66</c>); назад <c>f32b = 0.0</c> —
    /// каноническое значение, 444/502 живых full18 именно с нулём;</item>
    /// <item>full24 → m27: тот же перенос, хвост <c>01 x f32c</c> у 2.07 пары не имеет и
    /// отбрасывается;</item>
    /// <item>empty1/empty2 ↔ m11: пустая форма; empty1 (2 кадра) вверх идёт как пустая,
    /// назад получается empty2 (доминирующая, 118 кадров);</item>
    /// <item>n02/n04/one_f32/one_u8_f32/two_f32 — пары нет: каноническая пустая m11,
    /// счётчик <see cref="FallbackTrailCount"/>++ (50 кадров из 676 в рабочих капчах).</item>
    /// </list>
    /// </summary>
    private static bool TryBuildTrail(in TailInfo src, bool toClient21, out byte[] trail)
    {
        trail = Array.Empty<byte>();
        if (toClient21)
        {
            // 2.07 → 2.1
            if (src.Form == TrailForm.M11)
            {
                trail = [0x00, 0x00];
                return true;
            }
            if (src.Form != TrailForm.M27)
                return false; // сюда мост не пускает, но не бросаем

            trail = new byte[Full18Length];
            trail[0] = 0x00;
            trail[1] = 0x00;
            WriteFullFields(trail, src);
            trail[11] = 0x02;
            // [12..16) f32b = 0.0 — у 2.07 этих данных нет; [16..18) 00 00.
            return true;
        }

        // 2.1 → 2.07. Непарные формы — канонический пустой m11 (счётчик растёт).
        if (src.Form is not (TrailForm.Full18 or TrailForm.Full24))
        {
            trail = BuildEmpty207();
            return true;
        }

        trail = BuildFull207();
        WriteFullFields(trail, src);
        trail[11] = 0x02;
        trail[17] = 0x05;
        trail[18] = Marker207;
        return true;
    }

    /// <summary>Пустая 2.07-форма <c>00 05 66 00×8</c> (m11).</summary>
    private static byte[] BuildEmpty207()
    {
        var trail = new byte[Empty207Length];
        trail[0] = 0x00;
        trail[1] = 0x05;
        trail[2] = Marker207;
        return trail;
    }

    /// <summary>Заготовка полной 2.07-формы <c>00 00 A B kind f32a 02 00×5 05 66 00×8</c>.</summary>
    private static byte[] BuildFull207()
    {
        var trail = new byte[Full207Length];
        trail[0] = 0x00;
        trail[1] = 0x00;
        trail[17] = 0x05;
        trail[18] = Marker207;
        return trail;
    }

    private static void WriteFullFields(byte[] trail, in TailInfo src)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(trail.AsSpan(2), src.A);
        BinaryPrimitives.WriteUInt16LittleEndian(trail.AsSpan(4), src.B);
        trail[6] = src.Kind;
        BinaryPrimitives.WriteSingleLittleEndian(trail.AsSpan(7), src.F32A);
    }

    private static bool UsesCanonicalFallback(TrailForm form) => form
        is TrailForm.N02 or TrailForm.N04 or TrailForm.OneF32 or TrailForm.OneU8F32 or TrailForm.TwoF32;

    private static byte[] Assemble(ReadOnlySpan<byte> head, in TailInfo info, bool toClient21, byte[] trail)
    {
        var prefixLength = toClient21 ? 2 : 1;
        var length = head.Length + prefixLength + 1 + info.ItemIds.Length * 3 + trail.Length;
        var packet = new byte[length];
        head.CopyTo(packet);

        var at = head.Length;
        if (toClient21)
        {
            packet[at++] = 0x80;
            packet[at++] = 0x01;
        }
        else
        {
            packet[at++] = 0x00;
        }

        packet[at++] = info.Current;
        var itemTag = toClient21 ? ItemTag21 : ItemTag207;
        foreach (var id in info.ItemIds)
        {
            packet[at++] = itemTag;
            packet[at++] = 0x00;
            packet[at++] = id;
        }

        trail.CopyTo(packet, at);
        return packet;
    }

    private static bool AllZero(ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
            if (b != 0x00)
                return false;
        return true;
    }
}
