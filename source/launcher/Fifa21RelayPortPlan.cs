namespace AntiRevival.Launcher;

/// <summary>Computes the usable contiguous pairs in the FIFA 21 host's forwarded UDP relay range.</summary>
internal static class Fifa21RelayPortPlan
{
    public static int ContiguousMappedEnd(int start, int requestedEnd, IReadOnlySet<int> mappedPorts)
    {
        ArgumentNullException.ThrowIfNull(mappedPorts);
        int end = start - 1;
        for (int first = start; first + 1 <= requestedEnd; first += 2)
        {
            if (!mappedPorts.Contains(first) || !mappedPorts.Contains(first + 1)) break;
            end = first + 1;
        }
        return end;
    }

    public static int MatchCapacity(int start, int end) => end < start ? 0 : (end - start + 1) / 2;
}
