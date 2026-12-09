using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// The Coolify build pack the config sync sends for a given request -- the one answer both the provider's
/// PATCH and the orchestrator's decisions about that PATCH read.
/// </summary>
/// <remarks>
/// Plan item 2.19. The orchestrator wrapped a release command into the start only when detection was
/// confident about the builder, and every detector Defaults its Nixpacks builder, so no Rails, Laravel,
/// Prisma, Django or Alembic migration ever ran on Coolify. Deciding from the pack Coolify will actually
/// use means asking the same resolver the provider asks, over the same request, rather than a copy of it.
/// </remarks>
public static class CoolifySyncBuildPack
{
    /// <summary>The <c>build_pack</c> <see cref="CoolifyProvider.UpdateApplicationConfigAsync"/> sends for <paramref name="request"/>.</summary>
    public static string Resolve(UpdateProviderApplicationConfigRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CoolifyApiSupport.ResolveBuildPack(
            request.CoolifyBuildPack,
            request.DockerfilePath,
            request.Framework,
            request.OutputDirectory,
            request.BuildCommand,
            request.ComposeFileLocation,
            request.BuildContextDirectory);
    }
}
