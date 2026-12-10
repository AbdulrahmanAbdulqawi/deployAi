using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Data.Entities;

namespace DeployAI.Api.Services.AppModel;

/// <summary>
/// What a role change does to a kind the user set (owner decision D-F). A unit changed to a website loses
/// a private kind the user chose while it was a server, and the service says why in Settings; any other
/// role change keeps the user's kind.
/// </summary>
/// <remarks>
/// A website is always public: only a server can be made private (<c>ProjectAppServicesController.SetKind</c>
/// refuses a website). Kept, the private choice would hide the site the user had just said faces the
/// browser, and the Settings switch would show a kind nothing could explain.
/// </remarks>
public static class RoleChangeKindRule
{
    /// <summary>
    /// Applies a role chosen for the unit at <paramref name="unitPath"/> to the services made from it.
    /// Returns the notice written, or null when no user-set kind changed.
    /// </summary>
    /// <param name="services">The project's services; only target-made ones bound to the unit are touched.</param>
    /// <param name="unitPath">The unit, in <see cref="RepositoryPath"/> form.</param>
    /// <param name="role">The role the user chose, as stored on the spec override.</param>
    public static string? Apply(IEnumerable<Service> services, string unitPath, string role, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!DeploymentPartRoles.Is(role?.Trim(), DeploymentPartRoles.Website))
            return null;

        var notices = new List<string>();
        foreach (var service in services)
        {
            if (service.Origin != Service.Origins.Target
                || !string.Equals(service.UserKind, ServiceKindValues.Private, StringComparison.Ordinal)
                || RepositoryPath.Normalize(service.UnitPath ?? string.Empty) != unitPath)
            {
                continue;
            }

            // Public until the next sync derives the website's own kind (static or web) from its build:
            // the target's stored role, not this choice, is what that derivation reads.
            service.UserKind = null;
            service.Kind = ServiceKindValues.Web;
            service.KindNotice = $"You had made {service.Name} private. You then changed it to a website, and a website "
                + "is always reachable from the internet, so DeployAt cleared the private setting. "
                + "It takes effect on your next deploy.";
            service.UpdatedAt = now;
            notices.Add(service.KindNotice);
        }

        return notices.Count == 0 ? null : string.Join(" ", notices);
    }
}
