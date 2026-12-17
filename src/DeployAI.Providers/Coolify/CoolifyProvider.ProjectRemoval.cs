using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider : IProviderProjectRemoval
{
    public async Task<ProviderProjectRemovalOutcome> RemoveProjectIfEmptyAsync(
        ProviderCredentials credentials,
        string projectId,
        CancellationToken ct)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            switch (await ProjectIsEmptyAsync(session, projectId))
            {
                case null:
                    return ProviderProjectRemovalOutcome.CouldNotCheck;
                case false:
                    return ProviderProjectRemovalOutcome.NotEmpty;
            }

            using var request = CreateRequest(HttpMethod.Delete, session, $"projects/{Uri.EscapeDataString(projectId)}");
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return ProviderProjectRemovalOutcome.Removed;
            }

            _logger.LogWarning("Coolify refused to remove empty project {Project} ({Status}).", projectId, (int)response.StatusCode);
            return ProviderProjectRemovalOutcome.CouldNotCheck;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not remove Coolify project {Project}.", projectId);
            return ProviderProjectRemovalOutcome.CouldNotCheck;
        }
    }
}
