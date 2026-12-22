namespace FrogPlug.Server.Components.Shared;

public static class Format
{
    public static string Percent(double? value) => value switch
    {
        null => "—", > 0 and < 0.1 => "<0,1%", _ => $"{value:0.0}%"
    };

    public static string Speed(double? mbps) => mbps switch
    {
        null => "—", > 0 and < 0.001 => "<1 Кбит/с",
        < 1 => $"{mbps * 1000:0} Кбит/с", _ => $"{mbps:0.##} Мбит/с"
    };

    public static string Memory(FrogPlug.Core.NodeResources? s) =>
        s?.Ram is null ? "—" : $"{Bytes(s.Used)} из {Bytes(s.Total)}";

    public static string Coverage(long seconds) => seconds switch
    {
        < 60 => $"за {seconds} с", < 3600 => $"за {seconds / 60} мин",
        < 86400 => $"за {seconds / 3600} ч {seconds / 60 % 60} мин", _ => "за 24 ч"
    };

    public static string Bytes(long value)
    {
        if (value < 1024)
        {
            return $"{value} Б";
        }

        var units = new[] { "КБ", "МБ", "ГБ", "ТБ" };
        var number = (double)value;
        var index = -1;
        do
        {
            number /= 1024;
            index++;
        } while (number >= 1024 && index < units.Length - 1);

        return $"{number:0.##} {units[index]}";
    }

    public static string Date(DateTime? utc)
    {
        return utc is null ? "бессрочно" : utc.Value.ToLocalTime().ToString("dd.MM.yyyy");
    }

    public static string DateOrNever(DateTime? utc)
    {
        return utc is null ? "никогда" : utc.Value.ToLocalTime().ToString("dd.MM.yyyy");
    }

    public static string RelativeDays(DateTime? utc, DateTime now)
    {
        if (utc is null)
        {
            return "бессрочно";
        }

        var days = (int)Math.Ceiling((utc.Value - now).TotalDays);
        return days switch
        {
            < 0 => "истёк",
            0 => "сегодня",
            1 => "через 1 день",
            _ => $"через {days} дней"
        };
    }

    public static bool IsOnline(DateTime? lastActivityUtc, DateTime nowUtc)
    {
        return lastActivityUtc is { } activity && ToUtc(activity) >= ToUtc(nowUtc).AddMinutes(-5);
    }

    public static string LastSeen(DateTime? lastActivityUtc, DateTime nowUtc)
    {
        if (lastActivityUtc is null)
        {
            return "активности ещё не было";
        }

        var activity = ToUtc(lastActivityUtc.Value).ToLocalTime();
        var now = ToUtc(nowUtc).ToLocalTime();
        if (activity.Date == now.Date)
        {
            return $"был сегодня в {activity:HH:mm}";
        }

        if (activity.Date == now.Date.AddDays(-1))
        {
            return $"был вчера в {activity:HH:mm}";
        }

        return $"был {activity:dd.MM.yyyy} в {activity:HH:mm}";
    }

    private static DateTime ToUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }
}
