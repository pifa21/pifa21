namespace AntiRevival.Launcher;

/// <summary>Guest addresses and the advertised address for a FIFA 20 host session.</summary>
internal sealed record Fifa20HostNetworkPlan(string Primary, IReadOnlyList<string> Addresses, bool Internet)
{
    /// <summary>
    /// Add a relay as a guest path. Keep a working router address as primary; otherwise advertise the relay
    /// as the public gameplay address while retaining the local or ZeroTier address for nearby guests.
    /// </summary>
    public static Fifa20HostNetworkPlan AddRelay(string primary, IEnumerable<string> addresses, bool directInternet, string relayAddress)
    {
        if (string.IsNullOrWhiteSpace(relayAddress)) throw new ArgumentException("A relay address is required.", nameof(relayAddress));

        List<string> candidates = addresses.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!candidates.Contains(relayAddress, StringComparer.OrdinalIgnoreCase)) candidates.Add(relayAddress);
        return new Fifa20HostNetworkPlan(directInternet ? primary : relayAddress, candidates, true);
    }
}
