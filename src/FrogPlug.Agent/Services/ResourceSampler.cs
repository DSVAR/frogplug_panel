using System.Text.Json;
using FrogPlug.Core;

namespace FrogPlug.Agent.Services;

public sealed class ResourceSampler(ILogger<ResourceSampler> logger) : BackgroundService
{
    const string FileName="/var/lib/frogplug/resources-v1.json";
    public record Counters(long Total,long Idle,string? Nic,long Rx,long Tx);
    public record Minute(long End,long Bytes,long Seconds);
    public record History(string Boot,long Time,Counters Last,List<Minute> Minutes);
    volatile NodeResources? current;
    public NodeResources? Latest => current is {} s && DateTimeOffset.UtcNow.ToUnixTimeSeconds()-s.Time is >=0 and <35 ? s : null;
    static string[] Fields(string line)=>line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);

    public static Counters Parse(string cpu,string routes,string devices)
    {
        // guest and guest_nice are already included in user and nice.
        var ticks=Fields(cpu).Skip(1).Take(8).Select(long.Parse).ToArray();
        if(ticks.Length<5) throw new FormatException("Incomplete CPU counters");
        var nic=routes.Split('\n').Select(Fields)
            .Where(x=>x.Length>=8 && x[1]=="00000000" && x[7]=="00000000" && x[0]!="lo"
                && int.TryParse(x[3],System.Globalization.NumberStyles.HexNumber,null,out var flags) && (flags&1)!=0)
            .OrderBy(x=>int.TryParse(x[6],out var metric)?metric:int.MaxValue).FirstOrDefault()?[0];
        foreach(var line in devices.Split('\n'))
        {
            var pair=line.Split(':',2);
            if(pair.Length!=2 || pair[0].Trim()!=nic) continue;
            var bytes=Fields(pair[1]);
            if(bytes.Length>=9 && long.TryParse(bytes[0],out var rx) && long.TryParse(bytes[8],out var tx))
                return new(ticks.Sum(),ticks[3]+ticks[4],nic,rx,tx);
        }
        return new(ticks.Sum(),ticks[3]+ticks[4],null,0,0);
    }

    public static NodeResources Measure(History? prev,string boot,long now,Counters c,long total,long used,
        List<Minute> minutes,double seconds)
    {
        double? cpu=null,rx=null,tx=null;
        if(prev!=null && prev.Boot==boot && now>=prev.Time)
        {
            var p=prev.Last;
            long dt=c.Total-p.Total,idle=c.Idle-p.Idle;
            if(seconds is >0 and <35 && dt>0 && idle>=0 && idle<=dt) cpu=100d*(dt-idle)/dt;
            if(c.Nic!=null && c.Nic==p.Nic && c.Rx>=p.Rx && c.Tx>=p.Tx && now-prev.Time is >0 and <=120)
            {
                var down=c.Rx-p.Rx;
                var up=c.Tx-p.Tx;
                if(seconds is >0 and <35)
                {
                    rx=8d*down/seconds/1e6;
                    tx=8d*up/seconds/1e6;
                }
                var entry=new Minute(now,down+up,now-prev.Time);
                if(minutes.LastOrDefault() is {} last && last.End/60==now/60)
                    minutes[^1]=new(now,last.Bytes+entry.Bytes,last.Seconds+entry.Seconds);
                else minutes.Add(entry);
            }
        }
        minutes.RemoveAll(m=>m.End<=now-86400 || m.End>now);
        return new(now,cpu,total,used,c.Nic,rx,tx,
            c.Nic==null || minutes.Count==0 ? null : minutes.Sum(m=>m.Bytes),minutes.Sum(m=>m.Seconds));
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if(!OperatingSystem.IsLinux()) return;
        History? history=null;
        try
        {
            if(File.Exists(FileName)) history=JsonSerializer.Deserialize<History>(File.ReadAllText(FileName));
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException)
        {logger.LogWarning("Cannot read interface history");}
        var minutes=history?.Minutes ?? [];
        long stamp=0,saved=-1;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                var boot=File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
                var c=Parse(File.ReadLines("/proc/stat").First(),File.ReadAllText("/proc/net/route"),File.ReadAllText("/proc/net/dev"));
                var mem=File.ReadAllText("/proc/meminfo");
                var (total,used)=SystemInfo.ParseMemory(mem);
                if(!mem.Contains("MemAvailable:")) total=0;
                long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds(), tick=Environment.TickCount64;
                current=Measure(history,boot,now,c,total,used,minutes,stamp==0 ? 0 : (tick-stamp)/1000d);
                history=new(boot,now,c,minutes);
                stamp=tick;
                if(saved!=now/60)
                {
                    saved=now/60;
                    Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
                    File.WriteAllText(FileName+".tmp",JsonSerializer.Serialize(history));
                    File.Move(FileName+".tmp",FileName,true);
                }
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or FormatException or OverflowException or InvalidOperationException)
            {logger.LogWarning("Resource sampling or history write failed ({Type})",e.GetType().Name);}
        } while(await timer.WaitForNextTickAsync(token));
    }
}
