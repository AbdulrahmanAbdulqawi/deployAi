using DeployAI.Core.Domains;
using DeployAI.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>
/// Fails startup when <c>Platform__DnsProvider</c> names a provider DeployAt cannot write to, or one of that
/// provider's credential fields is not set (plan item 6.6), naming the key and never a value.
/// </summary>
/// <remarks>
/// Kept beside the provider factory rather than in <see cref="PlatformOptionsValidator"/>, which lives in
/// Infrastructure and cannot see the providers. Without it a misspelt provider or a missing secret would
/// surface as every platform app quietly keeping its sslip.io address, with the reason only in a deploy log.
/// </remarks>
public sealed class PlatformDnsOptionsValidator : IValidateOptions<PlatformOptions>
{
    private readonly IDnsZoneProviderFactory _dnsZones;

    public PlatformDnsOptionsValidator(IDnsZoneProviderFactory dnsZones) => _dnsZones = dnsZones;

    public ValidateOptionsResult Validate(string? name, PlatformOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.DnsProvider))
        {
            return ValidateOptionsResult.Success;
        }

        var provider = _dnsZones.GetZoneProvider(options.DnsProvider.Trim());
        if (provider is null)
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DnsProvider)} names a DNS provider DeployAt " +
                $"cannot write to. Use one of: {string.Join(", ", _dnsZones.All.Select(p => p.ProviderName))}.");
        }

        var missing = provider.CredentialFields
            .Where(f => !options.DnsCredentials.TryGetValue(f.Key, out var value) || string.IsNullOrWhiteSpace(value))
            .Select(f => $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DnsCredentials)}__{f.Key}")
            .ToList();
        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"DeployAt's own DNS ({provider.ProviderName}) is missing {string.Join(", ", missing)}.");
    }
}
