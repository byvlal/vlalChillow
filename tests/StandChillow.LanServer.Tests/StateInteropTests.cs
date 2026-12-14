using StandChillow.LanServer.Net.Match;
using Xunit;
using Xunit.Abstractions;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Межверсионный хвост <c>WorldObjectState</c>: 2.1 (<c>80 01 cur (02 00 id)* trail</c>) ↔
/// 2.07 (<c>00 cur (03 00 id)* trail</c>). Грамматика и счётчики форм —
/// <c>docs/PROTOCOL_STATE.md</c> §6, <c>tools/state-map/tail.py</c>.
/// <para>
/// Фикстуры — настоящие кадры из капч релея (см. <c>fixtures/state-interop/README.md</c>),
/// по одному на каждую встреченную форму трейлера, включая короткие/аномальные
/// (<c>full24</c>, <c>n04</c>, <c>one_f32</c>, <c>two_f32</c>, <c>05 65</c>).
/// </para>
/// </summary>
public sealed class StateInteropTests
{
    private const string CaptureRootDefault = "/home/vlal/chillow-lab/captures";

    private readonly ITestOutputHelper _output;

    public StateInteropTests(ITestOutputHelper output) => _output = output;

    /// <summary>Фикстура → поколение отправителя и ожидаемая форма трейлера.</summary>
    private static readonly (string File, bool Client21, string Form)[] Fixtures =
    [
        ("21_full18_f32b0.bin", true, "full18"),
        ("21_full18_f32b_nonzero.bin", true, "full18"),
        ("21_full24.bin", true, "full24"),
        ("21_empty2.bin", true, "empty2"),
        ("21_empty1.bin", true, "empty1"),
        ("21_n04.bin", true, "n04"),
        ("21_one_f32.bin", true, "one_f32"),
        ("21_two_f32.bin", true, "two_f32"),
        ("207_m27_tag66_kind4.bin", false, "m27"),
        ("207_m27_tag66_kind0.bin", false, "m27"),
        ("207_m27_tag65_kind4.bin", false, "m27"),
        ("207_m11.bin", false, "m11"),
    ];

    /// <summary>Формы, у которых есть пара у другого поколения и перенос без потерь.</summary>
    private static bool IsExactlyPaired(Tail tail) => tail.Form switch
    {
        "empty2" => true,
        "full18" => tail.F32B == 0f,      // у 2.07 f32b не переносится, назад идёт 0.0
        "m27" => tail.Marker == 0x66,     // 05 65 → 05 66: у 2.1 поля под маркер нет
        "m11" => tail.Marker == 0x66,     // то же для пустой формы
        _ => false,
    };

    [Fact]
    public void Fixtures_parse_as_declared()
    {
        foreach (var (file, client21, form) in Fixtures)
        {
            var raw = Load(file);
            var tail = ParseTail(raw, client21);
            Assert.NotNull(tail);
            Assert.Equal(form, tail!.Form);
            _output.WriteLine(
                $"{file}: len={raw.Length} tail={TailOf(raw).Length}B form={tail.Form} " +
                $"cur=0x{tail.Cur:x2} ids=[{string.Join(",", tail.Ids)}]");
        }
    }

    /// <summary>
    /// Главный golden-тест: после перевода хвост разбирается грамматикой получателя РОВНО до
    /// конца буфера, а голова до якоря не изменилась ни на байт.
    /// </summary>
    [Fact]
    public void Translation_fits_recipient_grammar_to_the_last_byte()
    {
        foreach (var (file, client21, _) in Fixtures)
        {
            var raw = Load(file);
            Assert.True(
                StateInterop.TryTranslate(raw, client21, !client21, out var translated),
                $"{file}: translation failed");

            var src = ParseTail(raw, client21);
            var dst = ParseTail(translated, !client21);
            Assert.NotNull(src);
            Assert.NotNull(dst);
            Assert.Equal(src!.Cur, dst!.Cur);
            Assert.Equal(src.Ids, dst.Ids);

            var anchorEnd = AnchorAt(raw) + AnchorLength;
            Assert.Equal(raw.AsSpan(0, anchorEnd).ToArray(), translated.AsSpan(0, anchorEnd).ToArray());

            var minTail = client21 ? StateInterop.MinTail207 : StateInterop.MinTail21;
            Assert.True(
                translated.Length - anchorEnd >= minTail,
                $"{file}: translated tail {translated.Length - anchorEnd}B < min {minTail}B");
            _output.WriteLine(
                $"{file}: head={anchorEnd}B tail {TailOf(raw).Length}B → " +
                $"{TailOf(translated).Length}B form={dst.Form} min={minTail}B");
        }
    }

    /// <summary>Парные формы: перевод туда-обратно даёт исходный хвост байт-в-байт.</summary>
    [Fact]
    public void Paired_forms_round_trip_exactly()
    {
        var checkedPairs = 0;
        foreach (var (file, client21, _) in Fixtures)
        {
            var raw = Load(file);
            var src = ParseTail(raw, client21);
            if (src is null || !IsExactlyPaired(src))
                continue;

            Assert.True(StateInterop.TryTranslate(raw, client21, !client21, out var there));
            Assert.True(StateInterop.TryTranslate(there, !client21, client21, out var back));
            Assert.Equal(TailOf(raw), TailOf(back));
            checkedPairs++;
            _output.WriteLine($"{file}: exact round trip ({src.Form})");
        }

        Assert.True(checkedPairs >= 5, $"too few paired fixtures: {checkedPairs}");
    }

    /// <summary>
    /// Непарные/потерянные поля: байт-в-байт назад не обязано, но перевод стабилен —
    /// повторный цикл даёт ровно тот же массив (каноническая фиксированная точка).
    /// </summary>
    [Fact]
    public void Lossy_forms_reach_a_stable_canonical_form()
    {
        foreach (var (file, client21, _) in Fixtures)
        {
            var raw = Load(file);
            Assert.True(StateInterop.TryTranslate(raw, client21, !client21, out var there));
            Assert.True(StateInterop.TryTranslate(there, !client21, client21, out var back));
            Assert.NotNull(ParseTail(back, client21));
            Assert.True(StateInterop.TryTranslate(back, client21, !client21, out var again));
            Assert.Equal(there, again);
            _output.WriteLine($"{file}: canonical fixed point, tail {there.Length - AnchorEnd(there)}B");
        }
    }

    /// <summary>Одинаковое поколение — не транслируем: passthrough решает вызывающий.</summary>
    [Fact]
    public void Same_generation_is_not_translated()
    {
        foreach (var client21 in new[] { true, false })
        {
            var raw = Load(client21 ? "21_full18_f32b0.bin" : "207_m27_tag66_kind4.bin");
            Assert.False(StateInterop.TryTranslate(raw, client21, client21, out var translated));
            Assert.Empty(translated);
        }
    }

    /// <summary>
    /// Релей своему поколению отдаёт ровно тот же объект, а не копию: ссылка и длина совпадают.
    /// </summary>
    [Fact]
    public void Relay_passthrough_keeps_the_same_array_and_length()
    {
        foreach (var (file, client21, _) in Fixtures)
        {
            var raw = Load(file);
            var payload = StateInterop.SelectForRelay(raw, client21, client21);
            Assert.NotNull(payload);
            Assert.Same(raw, payload);
            Assert.Equal(raw.Length, payload!.Length);
        }
    }

    /// <summary>Мусор: пусто, обрезка головы/якоря, битые теги, случайные байты — false без исключений.</summary>
    [Fact]
    public void Garbage_never_throws_and_never_translates()
    {
        Assert.False(StateInterop.TryTranslate(ReadOnlySpan<byte>.Empty, true, false, out var empty));
        Assert.Empty(empty);

        var full = Load("21_full18_f32b0.bin");
        var anchorEnd = AnchorAt(full) + AnchorLength;

        // Обрезано до якоря и в середине головы.
        Assert.False(StateInterop.TryTranslate(full.AsSpan(0, anchorEnd), true, false, out _));
        Assert.False(StateInterop.TryTranslate(full.AsSpan(0, 100), true, false, out _));

        // Битый тег элемента списка (первый элемент идёт сразу за 80 01 cur).
        var brokenTag = (byte[])full.Clone();
        brokenTag[anchorEnd + 3] = 0x07;
        Assert.False(StateInterop.TryTranslate(brokenTag, true, false, out _));

        // Битый трейлер: у n04 все шесть хвостовых байт нулевые.
        var brokenTrail = Load("21_n04.bin");
        var trailAt = AnchorEnd(brokenTrail) + 2 + 1 + 2 * 3;
        brokenTrail[trailAt + 4] = 0x7F;
        Assert.False(StateInterop.TryTranslate(brokenTrail, true, false, out _));

        // Детерминированный фуз: ни одного исключения наружу.
        var rng = new Random(20261214);
        for (var n = 0; n < 400; n++)
        {
            var junk = new byte[rng.Next(0, 300)];
            rng.NextBytes(junk);
            TranslateMustNotThrow(junk, true);
            TranslateMustNotThrow(junk, false);
        }

        // Мутации настоящего кадра: если перевод всё же удался, он обязан разбираться получателем.
        foreach (var (file, client21, _) in Fixtures)
        {
            var original = Load(file);
            for (var n = 0; n < 60; n++)
            {
                var mutated = (byte[])original.Clone();
                mutated[rng.Next(mutated.Length)] ^= (byte)(1 << rng.Next(8));
                if (StateInterop.TryTranslate(mutated, client21, !client21, out var translated))
                    Assert.NotNull(ParseTail(translated, !client21));
            }
        }
    }

    /// <summary>У непарных форм растёт счётчик канонических пустых — это и есть лог-счётчик.</summary>
    [Fact]
    public void Canonical_fallback_counter_grows_for_unpaired_forms()
    {
        var before = StateInterop.FallbackTrailCount;
        foreach (var file in new[] { "21_n04.bin", "21_one_f32.bin", "21_two_f32.bin" })
        {
            var raw = Load(file);
            Assert.True(StateInterop.TryTranslate(raw, true, false, out _));
        }

        Assert.Equal(3, StateInterop.FallbackTrailCount - before);
    }

    /// <summary>
    /// Полный прогон лабораторных капч (только чтение): все 676 кадров 2.1 и 204 кадра 2.07
    /// переводятся в валидный хвост получателя. На машине без капч тест пропускается.
    /// </summary>
    [Fact]
    public void All_lab_captures_translate()
    {
        var root = Environment.GetEnvironmentVariable("CHILLOW_STATE_CAPTURES")
            ?? CaptureRootDefault;
        if (!Directory.Exists(root))
        {
            _output.WriteLine($"skip: {root} отсутствует на этой машине");
            return;
        }

        var frames21 = 0;
        var frames207 = 0;
        var failures = 0;
        var backFailures = 0;
        var fixedPointFailures = 0;
        var forms21 = new SortedDictionary<string, int>();
        var forms207 = new SortedDictionary<string, int>();
        var failedNames = new List<string>();

        foreach (var file in Directory.EnumerateFiles(root, "*WorldObjectState*.bin").OrderBy(x => x))
        {
            var raw = File.ReadAllBytes(file);
            var anchor = AnchorAt(raw);
            if (anchor < 0)
                continue; // не State с якорем (например, служебный кадр без блока позы)
            var client21 = raw.Length > anchor + 7 && raw[anchor + 6] == 0x80 && raw[anchor + 7] == 0x01;

            var src = ParseTail(raw, client21);
            if (src is null)
            {
                failures++;
                failedNames.Add(Path.GetFileName(file));
                continue;
            }

            if (client21)
                frames21++;
            else
                frames207++;

            var forms = client21 ? forms21 : forms207;
            forms[src.Form] = forms.GetValueOrDefault(src.Form) + 1;

            if (!StateInterop.TryTranslate(raw, client21, !client21, out var translated))
            {
                failures++;
                failedNames.Add(Path.GetFileName(file));
                continue;
            }

            var dst = ParseTail(translated, !client21);
            var minTail = client21 ? StateInterop.MinTail207 : StateInterop.MinTail21;
            if (dst is null || translated.Length - AnchorEnd(raw) < minTail)
            {
                failures++;
                failedNames.Add(Path.GetFileName(file));
                continue;
            }

            if (!StateInterop.TryTranslate(translated, !client21, client21, out var back)
                || ParseTail(back, client21) is null)
            {
                backFailures++;
                continue;
            }

            if (!StateInterop.TryTranslate(back, client21, !client21, out var again)
                || !translated.AsSpan().SequenceEqual(again))
            {
                fixedPointFailures++;
            }
        }

        _output.WriteLine(
            $"2.1: {frames21} кадров, формы {string.Join(", ", forms21.Select(kv => $"{kv.Key}={kv.Value}"))}");
        _output.WriteLine(
            $"2.07: {frames207} кадров, формы {string.Join(", ", forms207.Select(kv => $"{kv.Key}={kv.Value}"))}");
        _output.WriteLine(
            $"не переведено: {failures}, обратный разбор: {backFailures}, " +
            $"фиксированная точка: {fixedPointFailures}");

        Assert.Empty(failedNames);
        Assert.Equal(0, backFailures);
        Assert.Equal(0, fixedPointFailures);
        Assert.True(frames21 > 0, "в капчах не нашлось кадров 2.1");
        Assert.True(frames207 > 0, "в капчах не нашлось кадров 2.07");
    }

    private static void TranslateMustNotThrow(byte[] junk, bool fromClient21)
    {
        try
        {
            StateInterop.TryTranslate(junk, fromClient21, !fromClient21, out var translated);
            if (translated.Length > 0)
                Assert.NotNull(ParseTail(translated, !fromClient21));
        }
        catch (Exception ex)
        {
            Assert.Fail($"TryTranslate threw on {Convert.ToHexString(junk)}: {ex}");
        }
    }

    private static string FixtureRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "server")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(
            dir!.FullName, "tests", "StandChillow.LanServer.Tests", "fixtures", "state-interop");
    }

    private static byte[] Load(string file)
    {
        var path = Path.Combine(FixtureRoot(), file);
        Assert.True(File.Exists(path), $"fixture missing: {path}");
        return File.ReadAllBytes(path);
    }

    private const int AnchorLength = 6;

    private static int AnchorAt(ReadOnlySpan<byte> raw)
    {
        for (var i = 0; i + AnchorLength <= raw.Length; i++)
        {
            if (raw[i] == 0x4B && raw[i + 1] is >= 1 and <= 7
                && raw[i + 2] == 0x01 && raw[i + 3] == 0xF1
                && raw[i + 4] == 0xAA && raw[i + 5] == 0x03)
                return i;
        }

        return -1;
    }

    private static int AnchorEnd(byte[] raw)
    {
        var anchor = AnchorAt(raw);
        Assert.True(anchor >= 0, "fixture has no pose anchor");
        return anchor + AnchorLength;
    }

    private static byte[] TailOf(byte[] raw) => raw[AnchorEnd(raw)..];

    /// <summary>Независимый от <see cref="StateInterop"/> разбор хвоста для проверки результата.</summary>
    private static Tail? ParseTail(byte[] raw, bool client21)
    {
        var anchor = AnchorAt(raw);
        if (anchor < 0)
            return null;
        var tail = raw.AsSpan(anchor + AnchorLength);

        int index;
        if (client21)
        {
            if (tail.Length < StateInterop.MinTail21 || tail[0] != 0x80 || tail[1] != 0x01)
                return null;
            index = 2;
        }
        else
        {
            if (tail.Length < StateInterop.MinTail207 || tail[0] != 0x00)
                return null;
            index = 1;
        }

        var current = tail[index++];
        var itemTag = client21 ? 0x02 : 0x03;
        var ids = new List<byte>();
        while (index + 3 <= tail.Length && tail[index] == itemTag && tail[index + 1] == 0x00)
        {
            ids.Add(tail[index + 2]);
            index += 3;
        }

        var r = tail[index..];
        var form = client21 ? Form21(r) : Form207(r);
        if (form is null)
            return null;

        var f32b = form == "full18" && r.Length >= 16
            ? BitConverter.ToSingle(r[12..16])
            : 0f;
        return new Tail(
            current, ids.ToArray(), form, index,
            f32b,
            form is "m11" ? r[2] : form == "m27" ? r[18] : (byte)0,
            form is "m27" or "full18" or "full24" ? BitConverter.ToUInt16(r[2..4]) : (ushort)0,
            form is "m27" or "full18" or "full24" ? BitConverter.ToUInt16(r[4..6]) : (ushort)0,
            form is "m27" or "full18" or "full24" ? r[6] : (byte)0,
            form is "m27" or "full18" or "full24" ? BitConverter.ToSingle(r[7..11]) : 0f);
    }

    private static string? Form21(ReadOnlySpan<byte> r)
    {
        if (r.Length == 1 && r[0] == 0x00)
            return "empty1";
        if (r.Length == 2 && r[0] == 0x00 && r[1] == 0x00)
            return "empty2";
        if (r.Length == 7 && (r[0] is 0x02 or 0x04) && Zero(r[1..]))
            return r[0] == 0x02 ? "n02" : "n04";
        if (r.Length == 7 && r[0] == 0x01 && r[5] == 0x00 && r[6] == 0x00)
            return "one_f32";
        if (r.Length == 8 && r[0] == 0x01 && r[6] == 0x00 && r[7] == 0x00)
            return "one_u8_f32";
        if (r.Length == 13 && r[0] == 0x01 && r[5] == 0x01 && r[11] == 0x00 && r[12] == 0x00)
            return "two_f32";
        if (r.Length == 18 && r[0] == 0x00 && r[1] == 0x00
            && r[11] == 0x02 && r[16] == 0x00 && r[17] == 0x00)
            return "full18";
        if (r.Length == 24 && r[0] == 0x00 && r[1] == 0x00
            && r[11] == 0x02 && r[16] == 0x01 && r[22] == 0x00 && r[23] == 0x00)
            return "full24";
        return null;
    }

    private static string? Form207(ReadOnlySpan<byte> r)
    {
        if (r.Length == 11 && r[0] == 0x00 && r[1] == 0x05
            && (r[2] is 0x65 or 0x66) && Zero(r[3..]))
            return "m11";
        if (r.Length == 27 && r[0] == 0x00 && r[1] == 0x00
            && r[11] == 0x02
            && Zero(r[12..17])
            && r[17] == 0x05 && (r[18] is 0x65 or 0x66)
            && Zero(r[19..]))
            return "m27";
        return null;
    }

    private static bool Zero(ReadOnlySpan<byte> span)
    {
        foreach (var b in span)
            if (b != 0x00)
                return false;
        return true;
    }

    private sealed record Tail(
        byte Cur,
        byte[] Ids,
        string Form,
        int Offset,
        float F32B,
        byte Marker,
        ushort A,
        ushort B,
        byte Kind,
        float F32A);
}
