namespace DeployAI.Core.AppSpec;

/// <summary>
/// What DeployAt tells the user wherever a volume is shown (doc 14 §5, plan items 3.41 and 3.42). One
/// sentence, kept in one place, so the volumes API, the deploy log and the Settings panel never word the
/// trade-off differently.
/// </summary>
public static class VolumeWarnings
{
    /// <summary>
    /// A volume ties a server to one machine: the new version cannot start beside the old one while both
    /// would write the same files, so the deploy stops the old container first.
    /// </summary>
    public const string ZeroDowntime =
        "A volume keeps files on one server, so deploys of this service stop it briefly and it cannot run on " +
        "more than one machine. For uploads and other files, object storage is usually the better choice.";

    /// <summary>
    /// For a volume in the compose file a Coolify compose plan deploys: Coolify reads it from that file
    /// itself, so DeployAt must not add it a second time.
    /// </summary>
    public const string ComposeManaged =
        "Coolify takes this volume from docker-compose.yml itself; DeployAt will not add it.";
}
