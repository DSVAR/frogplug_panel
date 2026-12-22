namespace FrogPlug.Agent.Cascade;

public sealed class LivePolicy
{
    readonly int[] misses = new int[3], healthy = new int[3];
    readonly long[] retry = new long[3];
    int[] order = [0,1,2];

    // One TLS target per exit. A shared outage tells us nothing about relative health.
    public int[] Update(long seconds, params double?[] ms)
    {
        if (ms.Length != 3) throw new ArgumentException(nameof(ms));
        if (ms.All(v => v == null))
        {
            Array.Clear(healthy);
            return order;
        }
        for (int i=0; i<3; i++)
        {
            var bad = ms[i] == null || (ms[i] > 1000 && ms.Any(x => x < 500));
            if (bad)
            {
                healthy[i]=0;
                if (++misses[i] >= (ms[i] == null ? 2 : 3)) retry[i]=seconds+20;
            }
            else
            {
                misses[i]=0;
                if (++healthy[i]>=4 && seconds>=retry[i]) retry[i]=0;
            }
        }
        return order = Enumerable.Range(0,3).OrderBy(i => retry[i]!=0)
            .ThenBy(i => retry[i]!=0 && misses[i]>0).ToArray();
    }
}
