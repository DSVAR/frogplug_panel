using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FrogPlug.Agent.Cascade;
using FrogPlug.Transports;

internal static class TransportTrial
{
    const string Dir = "/var/lib/frogplug-links18";
    const string Published = "/run/fp-link-public/transports.json";
    static readonly string[] Names = ["SSH", "WS/TLS", "QUIC", "Auto"];
    static readonly string[] Urls = ["https://www.gstatic.com/generate_204", "https://cp.cloudflare.com/"];
    internal record Sample(int Node, int Kind, int Site, int Ms);
    internal record Frame(long Time, Sample[] Samples, int[] Selected);
    sealed class Exit(int node)
    {
        readonly int[] ports = [32243+100*node,26801+node*10,26802+node*10];
        public readonly TransportPolicy Policy = new();
        int[]? order;
        long last;
        public int[] Routes() => Environment.TickCount64 - Volatile.Read(ref last) > 160000
            ? [ports[0]] : Volatile.Read(ref order) ?? [ports[0]];

        public int Current { get; private set; }
        public long Until { get; private set; }
        public void Update(Sample[] values, long start, long now)
        {
            int[] Site(int site) => values.Where(s => s.Node == node && s.Kind < 3 && s.Site == site)
                .OrderBy(s => s.Kind).Select(s => s.Ms).ToArray();
            int[] choices = Policy.Update(Environment.TickCount64 / 1000, Site(0), Site(1));
            Until = 0;
            var file = new FileInfo($"/run/fp-link-choices/{node}.json");
            try
            {
                if (file.Exists && file.LinkTarget == null && file.Length is > 0 and <= 512)
                {
                    var command = JsonSerializer.Deserialize<TrialCommand>(File.ReadAllText(file.FullName));
                    if (command != null && command.Valid(node,start,now) && choices.Contains(command.Kind) &&
                        values.Where(s => s.Node == node && s.Kind == command.Kind).All(s => s.Ms>0))
                    {
                        choices = choices.Prepend(command.Kind).Distinct().ToArray();
                        Until = command.Issued+900;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            Current = choices[0];
            Volatile.Write(ref order, choices.Select(i => ports[i]).ToArray());
            Volatile.Write(ref last, Environment.TickCount64);
        }
        public Task Serve(CancellationToken token)
        {
            var pool = new LoopbackPool(ports.Select(p => (p,false)), preference: Routes);
            foreach (int port in ports) pool.Start(port);
            return new LoopbackListener(pool, 128, TimeSpan.FromSeconds(5), 26803+node*10)
                .RunAsync(_ => { }, token);
        }
    }
    static async Task<Sample> Check(int node, int kind, int site, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
        if (node != 0)
        {
            int port = 26900+site*100+10*node+kind;
            handler.ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            };
        }
        using var client = new HttpClient(handler);
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var response = await client.GetAsync(Urls[site], HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.StatusCode == HttpStatusCode.NoContent)
                return new(node,kind,site, Math.Max(1, (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or SocketException) { }
        token.ThrowIfCancellationRequested();
        return new(node,kind,site,-1);
    }

    static async Task SampleAll(Exit[] exits, CancellationToken token)
    {
        string log = Dir + "/rounds.jsonl";
        var history = new List<Frame>();
        if (File.Exists(log))
            foreach (var line in File.ReadLines(log).TakeLast(4320))
            {
                try { if (JsonSerializer.Deserialize<Frame>(line) is { } frame) history.Add(frame); }
                catch (JsonException) { }
            }
        long start = history.FirstOrDefault()?.Time ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (now-start >= 72*3600) return;
            var samples = new List<Sample>();
            int round = history.Count;
            var selected = exits.Select(x => x.Current).ToArray();
            for (int j=0;j<2;j++)
            {
                int site = (round+j)%2;
                for (int i=0;i<5;i++)
                {
                    int kind = (i+round)%5;
                    if (kind == 4) samples.Add(await Check(0,0,site,token));
                    else samples.AddRange(await Task.WhenAll(Check(3,kind,site,token), Check(4,kind,site,token)));
                    await Task.Delay(150,token);
                }
            }
            var frame = new Frame(now,samples.ToArray(),selected);
            foreach (var exit in exits) exit.Update(frame.Samples,start,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await File.AppendAllTextAsync(log,JsonSerializer.Serialize(frame)+"\n",token);
            history.Add(frame);
            var results = history.SelectMany(x => x.Samples).GroupBy(x => (x.Node,x.Kind))
                .OrderBy(g => g.Key.Node).ThenBy(g => g.Key.Kind).Select(g =>
                {
                    var ms = g.Where(v => v.Ms>0).Select(v => v.Ms).Order().ToArray();
                    return new { g.Key.Node, Name = g.Key.Node==0 ? "MAIN" : Names[g.Key.Kind],
                        Total=g.Count(), Failed=g.Count()-ms.Length, P50=ms.Length==0?0:ms[(ms.Length-1)/2],
                        P95=TransportPolicy.P95(ms), Over500=ms.Count(v=>v>500),
                        Until = g.Key.Node==0 ? 0 : exits[g.Key.Node-3].Until,
                        Active = g.Key.Node!=0 && exits[g.Key.Node-3].Current==g.Key.Kind };
                }).ToArray();
            var state = new { Start=start, Time=DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Rows=results };
            await File.WriteAllTextAsync(Published+".tmp",JsonSerializer.Serialize(state),token);
            File.Move(Published+".tmp",Published,true);
        } while (await timer.WaitForNextTickAsync(token));
    }
    public static async Task Run(CancellationToken token)
    {
        var exits = new[] {new Exit(3),new Exit(4)};
        using var group = CancellationTokenSource.CreateLinkedTokenSource(token);
        var tasks = exits.Select(e=>e.Serve(group.Token)).Append(SampleAll(exits,group.Token)).ToArray();
        await Task.WhenAny(tasks);
        group.Cancel();
        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) when (group.IsCancellationRequested) { }
    }
}
