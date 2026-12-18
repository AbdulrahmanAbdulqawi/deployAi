namespace DeployAI.Core.Domains;

/// <summary>What one resolver said when asked about a hostname.</summary>
/// <param name="Answered">
/// Whether this resolver produced a usable reply. An authoritative "no such name" counts as
/// answered — it is information. A timeout or a server failure does not.
/// </param>
/// <param name="Note">Why it could not answer, when it could not. Surfaced to the user verbatim.</param>
public sealed record DnsObservation(
    string Resolver,
    bool Answered,
    IReadOnlyList<string> Addresses,
    string? AliasTarget = null,
    IReadOnlyList<string>? CertificateAuthorities = null,
    string? Note = null)
{
    public static DnsObservation Unreachable(string resolver, string note) =>
        new(resolver, Answered: false, Addresses: [], Note: note);
}

public static class DnsObservationCombiner
{
    /// <summary>
    /// Folds every resolver's answer into one result, and writes the findings that explain it.
    /// </summary>
    /// <remarks>
    /// Findings are built here rather than by the caller so that no path can produce a result with
    /// an empty explanation. A check that reports nothing reads exactly like a check that never
    /// ran, and the two lead to opposite decisions.
    /// </remarks>
    public static DnsCheckResult Combine(
        string hostname,
        string expectedAddress,
        IReadOnlyList<DnsObservation> observations)
    {
        var queried = observations.Select(o => o.Resolver).ToList();
        var answered = observations.Where(o => o.Answered).Select(o => o.Resolver).ToList();

        var addresses = observations
            .Where(o => o.Answered)
            .SelectMany(o => o.Addresses)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var alias = observations.FirstOrDefault(o => o.Answered && o.AliasTarget is not null)?.AliasTarget;

        var authorities = observations
            .Where(o => o.Answered)
            .SelectMany(o => o.CertificateAuthorities ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new DnsCheckResult(
            hostname,
            expectedAddress,
            queried,
            answered,
            addresses,
            alias,
            authorities,
            Findings: []);

        return result with { Findings = Describe(result, observations) };
    }

    /// <summary>
    /// What was found, first what it means and what to change. These sentences reach people who have never
    /// edited a DNS record, on the Domains page and in emails: "resolves to a CDN edge, proxied records
    /// break the HTTP-01 challenge" told them nothing they could act on.
    /// </summary>
    private static List<string> Describe(
        DnsCheckResult result,
        IReadOnlyList<DnsObservation> observations)
    {
        var findings = new List<string>();

        var unanswered = observations
            .Where(o => !o.Answered)
            .Select(o => $"{o.Resolver} did not answer: {o.Note ?? "no reply"}.");

        if (result.IsInconclusive)
        {
            findings.Add(
                $"Could not check where {result.Hostname} points, because nobody we asked answered. " +
                "That says nothing about your domain.");
            findings.AddRange(unanswered);
            return findings;
        }

        if (result.PointsAtTarget)
        {
            findings.Add($"{result.Hostname} points to {result.ExpectedAddress}, as it should.");
        }
        else if (result.IsProxiedByCdn)
        {
            findings.Add(
                $"Your domain company stands between visitors and your app: {result.Hostname} points to " +
                $"{string.Join(", ", result.ObservedAddresses)}, not to {result.ExpectedAddress}. Switch off " +
                "the proxy for this record (often called \"DNS only\"). You can switch it on again once the " +
                "address works.");
        }
        else if (result.AliasTarget is not null)
        {
            findings.Add(
                $"{result.Hostname} has a CNAME record that leads to {result.AliasTarget}. Remove that record " +
                $"and add an A record that points to {result.ExpectedAddress}.");
        }
        else if (result.ObservedAddresses.Count == 0)
        {
            findings.Add($"{result.Hostname} does not point anywhere yet. The record is missing, or it needs more time.");
        }
        else
        {
            findings.Add(
                $"{result.Hostname} points to {string.Join(", ", result.ObservedAddresses)}. " +
                $"It should point to {result.ExpectedAddress}.");
        }

        if (result.BlocksLetsEncrypt)
        {
            findings.Add(
                "Your domain does not let Let's Encrypt make its certificate, so browsers would warn people. " +
                "Add a CAA record for letsencrypt.org at your domain company. It now allows only " +
                $"{string.Join(", ", result.CertificateAuthorities)}.");
        }

        findings.AddRange(unanswered);
        return findings;
    }
}
