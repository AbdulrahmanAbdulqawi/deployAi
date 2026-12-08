using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>
/// Writes a deploy target's configuration mid-deploy: to the row, and to every instance of the
/// target the rest of the deploy reads.
/// </summary>
/// <remarks>
/// Both halves are needed, and each was once missing. Written only to the row, the deploy carried on
/// with the configuration it loaded at the start, and the config sync pushed that to Coolify,
/// undoing the build the provisioner had just arranged. Written only to the instance, it was lost
/// when the deploy marked its targets unchanged so the job's own saves would not overwrite the row.
/// </remarks>
internal static class DeployTargetConfigStore
{
    public static async Task SaveAsync(
        DeployAIDbContext db,
        Project project,
        DeployTarget target,
        DeployTargetConfig config,
        CancellationToken cancellationToken)
    {
        var configJson = config.ToJson();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE deploy_targets SET "ConfigJson" = {configJson} WHERE "Id" = {target.Id}""",
            cancellationToken);

        target.ConfigJson = configJson;
        var tracked = project.DeployTargets.FirstOrDefault(t => t.Id == target.Id);
        if (tracked is not null)
        {
            tracked.ConfigJson = configJson;
        }
    }
}
