using System.Net;
using System.Net.Http.Json;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Lists and deletes what one Coolify environment holds, then the environment (plan item 5.7, doc 14 DD-11).
/// </summary>
/// <remarks>
/// The listing uses the same reads the inventory does — the project's environments, then every
/// application, database and service placed by <c>environment_id</c> — so it finds things DeployAt never
/// recorded there. Every read that fails is <see cref="ProviderEnvironmentListingOutcome.CouldNotCheck"/>:
/// a 500 on the environment list must never read as "the preview is gone", or the row is marked removed
/// while its containers keep running and billing. Unverified against a live Coolify: whether
/// <c>GET /services</c> carries <c>environment_id</c>, and whether a delete is finished by the time the next
/// listing runs (Coolify queues deletions; a resource still listed simply waits for the next hourly run).
/// </remarks>
public sealed partial class CoolifyProvider : IProviderEnvironmentTeardown
{
    private const string ProductionEnvironmentName = "production";

    public async Task<ProviderEnvironmentListing> ListEnvironmentResourcesAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string environmentName,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);

            List<CoolifyEnvironmentOption>? environments;
            using (var request = CreateRequest(HttpMethod.Get, session, $"projects/{providerProjectId}/environments"))
            {
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new ProviderEnvironmentListing(ProviderEnvironmentListingOutcome.ProjectAbsent, [],
                        $"Coolify does not find project {providerProjectId}.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    return CouldNotCheck($"Coolify answered {(int)response.StatusCode} when asked for the environments of project {providerProjectId}.");
                }

                environments = await response.Content.ReadFromJsonAsync<List<CoolifyEnvironmentOption>>(cancellationToken);
            }

            if (environments is null)
            {
                return CouldNotCheck("Coolify returned no readable environment list.");
            }

            var environment = environments.FirstOrDefault(e => string.Equals(e.Name, environmentName, StringComparison.Ordinal));
            if (environment is null)
            {
                return new ProviderEnvironmentListing(
                    ProviderEnvironmentListingOutcome.EnvironmentAbsent, [],
                    $"Coolify lists no environment called {environmentName} in this project.");
            }

            if (environment.Id is not { } environmentId)
            {
                // Resources are placed by numeric id; without it nothing can be said about what is inside.
                return CouldNotCheck($"Coolify did not report an id for environment {environmentName}, so its contents could not be listed.");
            }

            var resources = new List<ProviderEnvironmentResource>();
            foreach (var (collection, kind) in ResourceCollections)
            {
                var elements = await ListJsonArrayAsync(session, collection, collection, cancellationToken);
                foreach (var element in elements)
                {
                    var uuid = ReadString(element, "uuid");
                    if (!string.IsNullOrWhiteSpace(uuid) && ReadInt(element, "environment_id") == environmentId)
                    {
                        resources.Add(new ProviderEnvironmentResource(kind, uuid, ReadString(element, "name") ?? uuid));
                    }
                }
            }

            return new ProviderEnvironmentListing(
                ProviderEnvironmentListingOutcome.Listed, resources,
                resources.Count == 0
                    ? $"Environment {environmentName} exists and holds nothing."
                    : $"Environment {environmentName} holds {resources.Count} resource(s).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CouldNotCheck($"DeployAt could not read environment {environmentName} from Coolify ({ex.GetType().Name}).");
        }
    }

    public async Task<ProviderTeardownStep> DeleteEnvironmentResourceAsync(
        ProviderCredentials credentials,
        ProviderEnvironmentResource resource,
        CancellationToken cancellationToken)
    {
        var collection = resource.Kind switch
        {
            ProviderEnvironmentResourceKind.Application => "applications",
            ProviderEnvironmentResourceKind.Database => "databases",
            _ => "services"
        };

        // Volumes go too: a preview holds no data worth keeping (owner decision D-O), and a volume left
        // behind keeps costing disk with nothing referencing it.
        return await SendDeleteAsync(
            credentials, $"{collection}/{resource.Id}{CoolifyApiSupport.ResourceCleanupQuery}", resource.Name, cancellationToken);
    }

    public async Task<ProviderTeardownStep> DeleteEnvironmentAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string environmentName,
        CancellationToken cancellationToken)
    {
        if (string.Equals(environmentName, ProductionEnvironmentName, StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderTeardownStep(false, "Refused: DeployAt never deletes a production environment.");
        }

        return await SendDeleteAsync(
            credentials, $"projects/{providerProjectId}/environments/{Uri.EscapeDataString(environmentName)}",
            $"environment {environmentName}", cancellationToken);
    }

    private static readonly (string Collection, ProviderEnvironmentResourceKind Kind)[] ResourceCollections =
    [
        ("applications", ProviderEnvironmentResourceKind.Application),
        ("databases", ProviderEnvironmentResourceKind.Database),
        ("services", ProviderEnvironmentResourceKind.Service),
    ];

    private async Task<ProviderTeardownStep> SendDeleteAsync(
        ProviderCredentials credentials, string path, string what, CancellationToken cancellationToken)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            using var request = CreateRequest(HttpMethod.Delete, session, path);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return new ProviderTeardownStep(true, $"Deleted {what}.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Already gone is the outcome a delete wants; the next listing is what proves it.
                return new ProviderTeardownStep(true, $"{what} was already gone.");
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return new ProviderTeardownStep(false,
                $"Coolify did not delete {what} ({(int)response.StatusCode}: {CoolifyApiSupport.ParseErrorMessage(body) ?? "no reason given"}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProviderTeardownStep(false, $"DeployAt could not reach Coolify to delete {what} ({ex.GetType().Name}).");
        }
    }

    private static ProviderEnvironmentListing CouldNotCheck(string detail) =>
        new(ProviderEnvironmentListingOutcome.CouldNotCheck, [], detail);
}
