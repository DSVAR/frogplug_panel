using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FrogPlug.Server.Services;

namespace FrogPlug.Tests;

public class CascadeCollectorTests
{
    static Comparison.Frame Frame(int node, long timestamp)
    {
        var ports = Enumerable.Range(28400 + node * 10, node == 3 ? 8 : 4).Append(31043 + 100 * node);
        return new(timestamp, ports.Select(p => new Comparison.Row(node,p,p>30000,"ok",0,46,3,0,0)).ToArray());
    }

    [Fact]
    public void MergedChannelsUsePanelSchemaAndOldestTime()
    {
        var data = Comparison.Merge(Frame(3,100), Frame(4,110),115);
        var snap = JsonSerializer.Deserialize<ChannelSnapshot>(JsonSerializer.Serialize(data))!;
        Assert.Equal(100, snap.Time);
        Assert.Equal(14, snap.Rows.Length);
        Assert.Equal(2, snap.Rows.Count(r => r.Reserve));
        Assert.All(snap.Rows.GroupBy(r => r.Node), g => Assert.Equal("Норма", ChannelMonitor.NodeStatus(g)));
    }

    [Fact]
    public void MixedMigrationKeepsEachSourceSeparate()
    {
        var old = Frame(4,101);
        old = old with { Rows = old.Rows.Select(r => r.Reserve ? r : r with { Port = r.Port - 1000 }).ToArray() };
        var nd = Frame(3,100);
        var mixed = Comparison.Merge(nd, old, 110, true, false);
        Assert.Equal(14, mixed.Rows.Length);
        Assert.Contains(mixed.Rows, r => r.Port == 27440);
        Assert.Contains(mixed.Rows, r => r.Port == 28430);
        Assert.Throws<InvalidDataException>(() => Comparison.Merge(nd, old, 110));
    }

    [Fact]
    public void RejectsStaleAndDuplicateFrames()
    {
        var nd = Frame(3,100);
        Assert.Throws<InvalidDataException>(() => Comparison.Merge(nd,Frame(4,150),150));
        nd.Rows[1] = nd.Rows[0];
        Assert.Throws<InvalidDataException>(() => Comparison.Merge(nd,Frame(4,100),100));
    }

    [Fact]
    public void CounterRetentionDoesNotTouchUnrelatedFiles()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var now = new DateTimeOffset(2026,12,18,0,6,0,TimeSpan.Zero);
            var keep = Path.Combine(dir.FullName,"metrics-not-a-date.jsonl.gz");
            File.WriteAllText(keep,"keep");
            SystemMetrics.Append(dir.FullName, "old"u8.ToArray(), now.AddHours(-49));
            SystemMetrics.Append(dir.FullName, "one"u8.ToArray(), now);
            SystemMetrics.Append(dir.FullName, "two"u8.ToArray(), now.AddSeconds(10));
            Assert.Equal(2, dir.GetFiles().Length);
            Assert.Equal("keep", File.ReadAllText(keep));
            using var file = File.OpenRead(Path.Combine(dir.FullName,"metrics-20261218T0000Z.jsonl.gz"));
            using var zip = new GZipStream(file,CompressionMode.Decompress);
            using var input = new StreamReader(zip,Encoding.UTF8);
            Assert.Equal("one\ntwo\n", input.ReadToEnd());
        }
        finally { dir.Delete(true); }
    }
}
