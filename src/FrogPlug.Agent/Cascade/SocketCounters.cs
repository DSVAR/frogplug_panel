using System.Globalization;
using System.Text.RegularExpressions;

namespace FrogPlug.Agent.Cascade;

public static class SocketCounters
{
    static readonly Regex Owner = new("\"ssh\",pid=(\\d+),", RegexOptions.CultureInvariant);
    static readonly Regex Field = new(@"\b(rtt|bytes_sent|bytes_received|bytes_retrans|backoff):([\d.]+)",
        RegexOptions.CultureInvariant);

    public static bool TryParse(string line, out int pid, out TcpSample sample)
    {
        sample = default;
        if (!int.TryParse(Owner.Match(line).Groups[1].Value, out pid) || pid <= 0) return false;
        long tx = 0, rx = 0, retrans = 0;
        int backoff = 0;
        double rtt = 0;
        foreach (Match m in Field.Matches(line))
        {
            string value = m.Groups[2].Value;
            switch (m.Groups[1].Value)
            {
                case "rtt": double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out rtt); break;
                case "bytes_sent": long.TryParse(value, out tx); break;
                case "bytes_received": long.TryParse(value, out rx); break;
                case "bytes_retrans": long.TryParse(value, out retrans); break;
                case "backoff": int.TryParse(value, out backoff); break;
            }
        }
        sample = new(rtt, tx, rx, retrans, backoff);
        return rtt > 0 && double.IsFinite(rtt);
    }

    public static (double Mbps, double Retry) Delta(TcpSample before, TcpSample after, double seconds)
    {
        if (seconds is <= 0 or > 30 || after.Sent < before.Sent || after.Received < before.Received ||
            after.Retrans < before.Retrans) return (0, 0);
        long tx = after.Sent - before.Sent;
        return (Math.Round((tx + (double)(after.Received - before.Received)) * 8 / seconds / 1e6, 3),
            Math.Round(Math.Min(100, 100d * (after.Retrans - before.Retrans) / Math.Max(1L, tx)), 2));
    }
}
