namespace DeployAI.Api.Services.AppModel;

/// <summary>
/// The words DeployAt uses about a persistent volume the repository declares (plan item 3.41). One place,
/// so the deployment plan, the app model (plan item 3.44) and the UI say the same thing.
/// </summary>
public static class VolumeWarnings
{
    /// <summary>
    /// Why a volume is not free: the old container holds the volume until it stops, so a deploy of a service
    /// with one is no longer zero-downtime on Coolify.
    /// </summary>
    public const string ZeroDowntime =
        "A volume stops zero-downtime deploys on Coolify: the old container stops before the new one starts. For uploaded files, object storage is preferred.";

    /// <summary>
    /// For a volume in the compose file a Coolify compose plan deploys: Coolify reads it from that file
    /// itself, so DeployAt must not add it a second time.
    /// </summary>
    public const string ComposeManaged =
        "Coolify takes this volume from docker-compose.yml itself; DeployAt will not add it.";
}
