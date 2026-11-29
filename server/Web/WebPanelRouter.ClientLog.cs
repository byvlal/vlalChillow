using System.Text;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Журнал ошибок клиента: страница присылает одну строку, когда медиа с вики
/// не загрузилось. Без этого «музыка не играет» снова превращается в угадывание:
/// сервер не видит ни трек, ни причину — файлы идут мимо него, напрямую с Fandom.
/// </summary>
/// <remarks>
/// <para>
/// Принимается только текст (не JSON): клиенту нечего терять, если формат не совпадёт.
/// Строка обрезается, переводы строк схлопываются — журнал не должен превращаться
/// в свалку, а подделка формата не должна ломать разбор.
/// </para>
/// <para>
/// Не чаще одной записи в две секунды на весь сервер: это диагностика, а не канал
/// связи, и поток ошибок от одной сломанной вкладки не имеет права съесть журнал.
/// </para>
/// </remarks>
public sealed partial class WebPanelRouter
{
    private const int ClientLogMaxChars = 300;
    private const int ClientLogGapMs = 2000;

    private long _lastClientLogTick = long.MinValue;

    private WebResponse ClientError(WebRequestContext request)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastClientLogTick);
        if (last != long.MinValue && now - last < ClientLogGapMs)
            return WebResponse.Text("ok");

        Interlocked.Exchange(ref _lastClientLogTick, now);

        string text;
        try
        {
            text = Encoding.UTF8.GetString(request.Body);
        }
        catch (Exception)
        {
            text = "";
        }

        var line = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t')
                line.Append(' ');
            else if (!char.IsControl(ch))
                line.Append(ch);
            if (line.Length >= ClientLogMaxChars)
                break;
        }

        var message = line.ToString().Trim();
        if (message.Length == 0)
            message = "(пусто)";

        Console.WriteLine($"[web] клиент {request.RemoteAddress}: {message}");
        return WebResponse.Text("ok");
    }
}
