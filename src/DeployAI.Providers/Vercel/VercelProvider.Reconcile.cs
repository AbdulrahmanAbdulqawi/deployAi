using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Vercel;

/// <summary>
/// Reads what Vercel has now for the projects an app deploys to (plan item 3.20), so references to a
/// website's address resolve against Vercel rather than against what DeployAI last wrote.
/// </summary>
/// <remarks>
/// Vercel has no private network and hosts no databases, so the only live facts are whether the
/// project exists and its production origins. The origins and the primary come from the same walk and
/// the same pick as <see cref="ListProductionWebsiteOriginsAsync"/> and
/// <see cref="ResolvePublicWebsiteUrlAsync"/>: the split-origin wiring has been writing that primary
/// into servers' CORS and API settings, and a second answer to "what is this site's address" is the
/// drift live state exists to remove.
/// </remarks>
public sealed partial class VercelProvider : IProviderAppReconciler
{
    internal const string NoProductionAddressYetReason = "Vercel did not report a production address yet";
    internal const string NoDatabasesReason = "Vercel does not host databases; DeployAt cannot read this one from Vercel";

    public async Task<ProviderLiveState> ReadLiveStateAsync(
        ProviderCredentials credentials,
        LiveStateRequest request,
        CancellationToken cancellationToken)
    {
        // One project at a time: Vercel rate-limits, and a 429 here costs only that project a
        // could-not-read rather than every project in the request.
        var applications = new List<LiveApplication>(request.Applications.Count);
        foreach (var application in request.Applications)
        {
            applications.Add(await ReadLiveApplicationAsync(credentials, application.Id, cancellationToken));
        }

        var databases = request.DatabaseIds
            .Select(id => new LiveDatabase(id, null, LiveReadState.CouldNotRead, NoDatabasesReason, null))
            .ToList();

        return new ProviderLiveState(applications, databases);
    }

    private async Task<LiveApplication> ReadLiveApplicationAsync(
        ProviderCredentials credentials,
        string projectId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return Unread(projectId, LiveReadState.CouldNotRead, "This app has no Vercel project recorded against it yet.");
        }

        HttpResponseMessage response;
        try
        {
            using var projectRequest = CreateRequest(
                HttpMethod.Get, $"v9/projects/{Uri.EscapeDataString(projectId)}", credentials.Token);
            response = await _httpClient.SendAsync(projectRequest, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A timeout surfaces as a TaskCanceledException the caller did not ask for.
            return Unread(projectId, LiveReadState.CouldNotRead,
                $"DeployAt could not reach Vercel to read this project ({ex.GetType().Name}).");
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return Unread(projectId, LiveReadState.NotFound, "The project this app deploys to no longer exists on Vercel.");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Unread(projectId, LiveReadState.CouldNotRead,
                    "Vercel refused the token, so DeployAt could not read this project.");
            }

            if (!response.IsSuccessStatusCode)
            {
                // The body is never echoed: it is Vercel's text, not an answer for the user.
                return Unread(projectId, LiveReadState.CouldNotRead,
                    $"Vercel answered {(int)response.StatusCode} when asked for this project.");
            }

            VercelProjectWithLink? project;
            try
            {
                project = await response.Content.ReadFromJsonAsync<VercelProjectWithLink>(cancellationToken);
            }
            catch (JsonException)
            {
                project = null;
            }

            if (project is null || string.IsNullOrWhiteSpace(project.Id))
            {
                return Unread(projectId, LiveReadState.CouldNotRead, "Vercel's answer about this project could not be read.");
            }

            return await ReadProductionOriginsAsync(credentials, projectId, project, cancellationToken);
        }
    }

    private async Task<LiveApplication> ReadProductionOriginsAsync(
        ProviderCredentials credentials,
        string requestedId,
        VercelProjectWithLink project,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> aliases;
        try
        {
            aliases = await CollectProductionWebsiteAliasesAsync(credentials, project.Id, project, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The project exists — that much Vercel answered — but its addresses were not read. Found
            // with no domains would read as "this project has no address", so a walk that never
            // finished is could-not-read: a consumer that checks only State must see the difference.
            return Unread(requestedId, LiveReadState.CouldNotRead,
                $"The project exists on Vercel, but DeployAt could not read its production addresses ({ex.GetType().Name}).");
        }

        var origins = ProductionOrigins(aliases);
        if (origins.Count == 0)
        {
            // The resolver would guess "<name>.vercel.app" here; a guess is not something Vercel reported.
            return Found(requestedId, [], NoProductionAddressYetReason);
        }

        var primary = PrimaryProductionOrigin(aliases, project.Name);
        var domains = primary is null
            ? origins
            : origins
                .Where(origin => !string.Equals(origin, primary, StringComparison.OrdinalIgnoreCase))
                .Prepend(primary)
                .ToList();

        return Found(requestedId, domains, null);
    }

    private static LiveApplication Found(string id, IReadOnlyList<string> domains, string? reason) =>
        new(id, LiveReadState.Found, reason, domains, null, null, null, null, null, null);

    private static LiveApplication Unread(string id, LiveReadState state, string reason) =>
        new(id, state, reason, [], null, null, null, null, null, null);
}
