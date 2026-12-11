using YamlDotNet.RepresentationModel;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// The parts of a compose file that would put its containers on a Docker network the compose project
/// does not own. <see cref="IsInconclusive"/> keeps "declares none" apart from "could not read it".
/// </summary>
/// <param name="Escapes">One plain sentence per escape, naming the service or network.</param>
public sealed record ComposeNetworkEscapes(IReadOnlyList<string> Escapes, bool IsInconclusive, string? ParseError)
{
    public static ComposeNetworkEscapes Inconclusive(string error) => new([], true, error);
}

public static partial class ComposeFileReader
{
    /// <summary>
    /// Every way the file joins a network outside its own compose project: a top-level network that is
    /// <c>external</c> or names an existing Docker network with <c>name:</c>, and a service
    /// <c>network_mode</c> other than <c>none</c> or <c>service:&lt;other service&gt;</c>.
    /// </summary>
    /// <remarks>
    /// On DeployAt's shared server each user has a network of their own (plan item 6.2), and Coolify
    /// attaches a compose app to it. A compose file can still join <c>coolify</c>, another user's
    /// <c>deployat-u…</c> network, or the host's, by declaring it; Coolify deploys it as written
    /// (review of 6.2). Networks the file creates for itself are its own and are not escapes.
    /// </remarks>
    public static ComposeNetworkEscapes ReadNetworkEscapes(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return ComposeNetworkEscapes.Inconclusive("The compose file was empty.");
        }

        YamlMappingNode root;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(content));
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode mapping)
            {
                return ComposeNetworkEscapes.Inconclusive("The compose file's root is not a mapping.");
            }

            root = mapping;
        }
        catch (Exception ex)
        {
            return ComposeNetworkEscapes.Inconclusive(ex.Message);
        }

        var escapes = new List<string>();
        if (TryGet(root, "networks") is YamlMappingNode networks)
        {
            foreach (var (key, value) in networks.Children)
            {
                if (key is not YamlScalarNode { Value: { } name } || value is not YamlMappingNode network)
                {
                    continue;
                }

                var external = TryGet(network, "external");
                var dockerName = Scalar(TryGet(network, "name"));
                if (external is YamlMappingNode externalMap)
                {
                    // The old spelling: external: { name: coolify }.
                    var named = Scalar(TryGet(externalMap, "name")) ?? dockerName ?? name;
                    escapes.Add($"the network '{name}' is external (it joins the existing network '{named}')");
                }
                else if (external is YamlScalarNode { Value: { } flag } && IsTrue(flag))
                {
                    escapes.Add($"the network '{name}' is external (it joins the existing network '{dockerName ?? name}')");
                }
                else if (dockerName is not null)
                {
                    escapes.Add($"the network '{name}' is given the Docker name '{dockerName}', which joins a network of that name if one exists");
                }
            }
        }

        if (TryGet(root, "services") is YamlMappingNode services)
        {
            foreach (var (key, value) in services.Children)
            {
                if (key is not YamlScalarNode { Value: { } service } || value is not YamlMappingNode definition)
                {
                    continue;
                }

                var mode = Scalar(TryGet(definition, "network_mode"))?.Trim();
                if (mode is null ||
                    string.Equals(mode, "none", StringComparison.OrdinalIgnoreCase) ||
                    mode.StartsWith("service:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                escapes.Add($"the service '{service}' sets network_mode: {mode}");
            }
        }

        return new ComposeNetworkEscapes(escapes, IsInconclusive: false, ParseError: null);
    }

    private static bool IsTrue(string value) =>
        value.Trim().ToLowerInvariant() is "true" or "yes" or "on";
}
