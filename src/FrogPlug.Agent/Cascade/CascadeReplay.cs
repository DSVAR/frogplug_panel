using System.Text.Json;

namespace FrogPlug.Agent.Cascade;

// Offline NDJSON protocol. No host configuration, listeners, keys or service actions.
public static class CascadeReplay
{
    public record Input(int Port, bool Reserve, long Generation, bool Ready, int Active,
        long Total, bool? Success, TcpSample? Sample);
    public record Frame(double Time, Input[] Channels, int[] Expected);

    public static int Run(TextReader reader, TextWriter output)
    {
        var pool = new Dictionary<int, (long Generation, ChannelPolicy Channel)>();
        int frames = 0, differences = 0;
        double last = -1;
        while (reader.ReadLine() is { } line)
        {
            var frame = JsonSerializer.Deserialize<Frame>(line);
            if (frame is not { Channels.Length: > 0 and <= 64, Expected: not null }
                || frame.Time < last || frame.Time < 0 || !double.IsFinite(frame.Time))
                throw new InvalidDataException("Invalid cascade frame");
            last = frame.Time;
            var channels = new List<ChannelPolicy>();
            var seen = new HashSet<int>();
            foreach (var input in frame.Channels)
            {
                if (!seen.Add(input.Port) || input.Port is < 1 or > 65535 || input.Active < 0 || input.Total < 0)
                    throw new InvalidDataException("Invalid channel");
                if (!pool.TryGetValue(input.Port, out var item) || item.Generation != input.Generation
                    || item.Channel.Reserve != input.Reserve)
                    pool[input.Port] = item = (input.Generation, new(input.Port, input.Reserve));
                var c = item.Channel;
                c.Ready = input.Ready;
                c.Active = input.Active;
                c.Total = input.Total;
                if (input.Success is bool ok) c.Health(ok);
                if (input.Sample is { } sample) c.Sample(last, sample);
                channels.Add(c);
            }
            foreach (var port in pool.Keys.Except(seen).ToArray()) pool.Remove(port);
            var order = ChannelPolicy.Rank(channels, last).Select(c => c.Port);
            frames++;
            if (!order.SequenceEqual(frame.Expected))
            {
                differences++;
                if (differences <= 5) output.WriteLine($"Mismatch frame {frames}");
            }
        }
        output.WriteLine($"Frames={frames} Differences={differences}");
        return frames > 0 && differences == 0 ? 0 : 1;
    }
}
