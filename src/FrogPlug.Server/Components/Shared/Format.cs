namespace FrogPlug.Server.Components.Shared;

public static class Format
{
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
