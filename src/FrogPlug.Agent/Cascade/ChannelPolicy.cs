namespace FrogPlug.Agent.Cascade;

public readonly record struct TcpSample(double Rtt, long Sent, long Received, long Retrans, int Backoff);

// Single writer. Use monotonic seconds and a fresh instance per SSH generation.
public sealed class ChannelPolicy(int port, bool reserve = false)
{
    public int Port { get; } = port;
    public bool Reserve { get; } = reserve;
    public bool Ready { get; set; }
    public int Active { get; set; }
    public long Total { get; set; }
    public bool Down { get; private set; }
    internal bool Verified { get; set; }
    internal long Activations { get; set; }
    internal int Connected { get; set; }
    public bool Blocked { get; private set; }
    public bool Busy { get; private set; }
    public double Cost { get; private set; }
    double stamp = double.NegativeInfinity;
    (double Time, TcpSample Sample)? previous;
    int bad, good, misses, hits;

    public void Health(bool success)
    {
        misses = success ? 0 : misses + 1;
        hits = success ? hits + 1 : 0;
        if (misses >= 3) Down = true;
        if (hits >= 2) Down = false;
    }

    public void Sample(double now, TcpSample sample)
    {
        if (sample.Rtt <= 0 || !double.IsFinite(sample.Rtt)) return;
        var last = previous;
        previous = (now, sample);
        if (last is not { } p || now - p.Time is <= 0 or >= 8) return;
        var sent = Math.Max(0, sample.Sent - p.Sample.Sent);
        var rate = Math.Max(0, (double)sent + sample.Received - p.Sample.Received) / (now - p.Time);
        var retry = Math.Max(0, sample.Retrans - p.Sample.Retrans) / (double)Math.Max(65536, sent);
        bool degraded = sample.Rtt > 180 || sample.Backoff >= 2 || retry > .10;
        bad = degraded ? bad + 1 : 0;
        good = !degraded && sample.Rtt < 125 && retry < .04 ? good + 1 : 0;
        if (bad >= 3) Blocked = true;
        if (good >= 3) Blocked = false;
        Busy = rate > 393216 || (Busy && rate > 131072);
        double cost = Math.Min(6, rate / 262144) + Math.Min(6, Math.Max(0, sample.Rtt - 65) / 20)
            + Math.Min(4, 40 * retry);
        Cost = .6 * cost + .4 * Cost;
        stamp = now;
    }

    public static ChannelPolicy[] Rank(IEnumerable<ChannelPolicy> channels, double now) =>
        channels.Where(c => c.Ready).OrderBy(c =>
        {
            bool fresh = now - c.stamp is >= 0 and < 8;
            return (c.Down, c.Reserve || fresh && c.Blocked, !c.Reserve && fresh && c.Blocked,
                fresh && c.Busy, c.Active + (fresh ? c.Cost : 0), c.Total);
        }).ToArray();
}
