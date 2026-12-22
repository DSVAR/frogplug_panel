namespace FrogPlug.Agent.Cascade;

// One writer per exit. Transport indices are fixed: SSH, WS/TLS, QUIC.
// A trial decision never changes the production endpoints.
public sealed class TransportPolicy
{
    readonly Queue<int>[] windows = [new(), new(), new()];
    readonly int[] misses = new int[3], hits = new int[3];
    int challenger = -1, streak;
    long changed;
    public int Current { get; private set; }
    public int Switches { get; private set; }
    public static int P95(IEnumerable<int> data)
    {
        var a = data.Order().ToArray();
        return a.Length == 0 ? 0 : a[(int)Math.Ceiling(.95 * a.Length) - 1];
    }
    int Score(int i) => P95(windows[i]) + 4000 * windows[i].Count(x => x == 4000) / Math.Max(1, windows[i].Count);

    // Nonpositive = failed HTTPS 204. Ignore a target that failed across all candidates.
    public int[] Update(long seconds, int[] google, int[] cloudflare)
    {
        if (google.Length != 3 || cloudflare.Length != 3) throw new ArgumentException("Expected 3 transports");
        var valid = new[] { google, cloudflare }.Where(row => row.Any(v => v > 0)).ToArray();
        if (valid.Length == 0)
        {
            streak = 0;
            return [Current];
        }
        for (int i = 0; i < 3; i++)
        {
            bool ok = valid.All(row => row[i] > 0);
            hits[i] = ok ? hits[i] + 1 : 0;
            misses[i] = valid.All(row => row[i] <= 0) ? misses[i] + 1 : 0;
            foreach (var target in valid)
            {
                windows[i].Enqueue(target[i] > 0 ? Math.Min(target[i],3999) : 4000);
                if (windows[i].Count > 60) windows[i].Dequeue();
            }
        }
        int[] ready = Enumerable.Range(0,3).Where(i => hits[i] >= 2).OrderBy(Score).ToArray();
        int best = ready.FirstOrDefault(Current);
        bool failed = misses[Current] >= 3;
        bool better = best != Current && windows[best].Count >= 30 && seconds - changed >= 600 &&
            Score(best) + 35 < Score(Current) && Score(best) < Score(Current) * .8;
        streak = better ? (best == challenger ? streak + 1 : 1) : 0;
        challenger = best;
        if (best != Current && (failed || streak >= 5))
        {
            Current = best;
            changed = seconds;
            Switches++;
            streak = 0;
        }
        return ready.Prepend(Current).Distinct().ToArray();
    }
}
