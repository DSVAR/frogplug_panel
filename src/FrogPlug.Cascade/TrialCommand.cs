namespace FrogPlug.Transports;

public sealed record TrialCommand(int Version, int Node, int Kind, long Start, long Issued)
{
    public bool Valid(int node, long start, long now) =>
        Version == 1 && Node == node && node is 3 or 4 && Kind is >= -1 and <= 2 &&
        Start == start && start > 0 && start <= Issued && Issued <= now &&
        now - Issued < 900 && now - start < 72*3600;
}
