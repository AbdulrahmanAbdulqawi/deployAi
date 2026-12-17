namespace DeployAI.Core.AppSpec;

/// <summary>
/// How much is known about one live service or datastore. <see cref="NotCreated"/> ("not there") and
/// <see cref="CouldNotRead"/> ("could not look") are different answers and must never collapse into
/// one: the first is a fact about the environment, the second is a gap in what DeployAI managed to read.
/// </summary>
public enum FactState
{
    /// <summary>The resource exists and its facts were read.</summary>
    Known,

    /// <summary>The resource does not exist yet (first deploy, or it was never provisioned).</summary>
    NotCreated,

    /// <summary>DeployAI could not read the resource (provider error, missing credential); its state is unknown.</summary>
    CouldNotRead
}

/// <summary>
/// What was read from the provider about one service of an <see cref="AppSpec"/>, this deploy.
/// <paramref name="Reason"/> explains a non-<see cref="FactState.Known"/> state in plain words and must
/// never carry a secret.
/// </summary>
public sealed record ServiceFacts(
    string Name,
    FactState State,
    string? PublicUrl,
    IReadOnlyList<string> PublicOrigins,
    string? PrivateHost,
    int? Port,
    string? Reason);

/// <summary>
/// What was read from the provider about one datastore of an <see cref="AppSpec"/>, this deploy.
/// <paramref name="InternalUrl"/> is the connection URL inside the environment's network and holds
/// the password: it is a secret wherever it ends up.
/// </summary>
public sealed record DatastoreFacts(
    string Name,
    DatastoreEngine Engine,
    FactState State,
    string? InternalUrl,
    string? Reason)
{
    /// <summary>Keeps the connection URL (and its password) out of logs and exception text.</summary>
    public override string ToString() =>
        $"DatastoreFacts {{ Name = {Name}, Engine = {Engine}, State = {State}, "
        + $"InternalUrl = {(InternalUrl is null ? "null" : "***")}, Reason = {Reason} }}";
}

/// <summary>
/// The live facts of one environment that <see cref="ReferenceResolver"/> resolves references
/// against. Read fresh every deploy; a resource absent from both lists is treated as "could not look",
/// never as "not there".
/// </summary>
public sealed record LiveFacts(
    IReadOnlyList<ServiceFacts> Services,
    IReadOnlyList<DatastoreFacts> Datastores);

/// <summary>The deploy-wide inputs of the <see cref="SystemVariables"/>.</summary>
public sealed record SystemContext(string EnvironmentName, string? CommitSha);
