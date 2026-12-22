using System.Text.Json;
using FrogPlug.Agent.Cascade;

internal static class LiveExit
{
    internal static async Task Run(int node, CancellationToken stop)
    {
        int[] ports = [28502+node*10, 32243+100*node, 28501+node*10];
        string[] names = ["QUIC","SSH","WS/TLS"];
        var policy = new LivePolicy();
        var order = ports;
        var pool = new LoopbackPool(ports.Select(p => (p,false)), preference: () => Volatile.Read(ref order));
        foreach (int port in ports) pool.Start(port);
        using var notify = new SystemdNotifier(Environment.GetEnvironmentVariable("NOTIFY_SOCKET") ?? "");
        var listener = new LoopbackListener(pool,512,TimeSpan.FromSeconds(15),32443+100*node)
            .RunAsync(_ => { },stop);
        var file = $"/run/fp-live-{node}/live-{node}.json";
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(5));
        bool ready=false;
        while (!stop.IsCancellationRequested)
        {
            if (listener.IsCompleted) { await listener; throw new IOException("Listener stopped"); }
            var ms = await Task.WhenAll(ports.Select(p => Comparison.Ping(p,stop)));
            var rank = policy.Update(Environment.TickCount64/1000,ms);
            var next = rank.Select(i => ports[i]).ToArray();
            if (!ready || next[0]!=order[0]) Console.WriteLine($"Exit {node} selected {names[rank[0]]}");
            Volatile.Write(ref order,next);
            var data = new { Time=DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Selected=names[rank[0]],
                Rows=ports.Select((p,i)=> new { Name=names[i], Ms=ms[i], pool.Counts(p).Active, pool.Counts(p).Total }) };
            try
            {
                File.WriteAllText(file+".tmp",JsonSerializer.Serialize(data));
                File.Move(file+".tmp",file,true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine(e.GetType().Name); }
            if (!ready) { notify.Send("READY=1"); ready=true; }
            notify.Send("WATCHDOG=1");
            if (!await tick.WaitForNextTickAsync(stop)) break;
        }
        await listener;
    }
}
