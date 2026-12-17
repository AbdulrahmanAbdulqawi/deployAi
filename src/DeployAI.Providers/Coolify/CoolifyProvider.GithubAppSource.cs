using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// The GitHub App a Coolify builds a repository through (plan item 6.7). On DeployAt's servers there is
/// one, named by the operator; this is how DeployAt asks whether Coolify still has it, and whether its
/// installation can read the repository about to be created, before Coolify's clone finds out.
/// </summary>
public sealed partial class CoolifyProvider : IGithubAppSourceReader
{
    public async Task<GithubAppSourceResult> FindGithubAppAsync(
        ProviderCredentials credentials,
        string uuid,
        CancellationToken cancellationToken)
    {
        var listing = await TryListGithubAppSourcesAsync(credentials, cancellationToken);
        if (listing.Apps is null)
        {
            return new GithubAppSourceResult(GithubAppSourceLookup.Unreadable, null, listing.Failure!);
        }

        var app = listing.Apps.FirstOrDefault(a => string.Equals(a.Uuid, uuid.Trim(), StringComparison.Ordinal));
        if (app is null)
        {
            return new GithubAppSourceResult(GithubAppSourceLookup.NotListed, null, "Coolify lists no GitHub App with that uuid.");
        }

        if (IsBuiltInPublicSource(app))
        {
            // It has no installation, so it can never read a private repository and Coolify answers 500
            // when asked for its repositories (docs/research/coolify-api.md).
            return new GithubAppSourceResult(GithubAppSourceLookup.NotListed, null,
                "That uuid is Coolify's built-in Public GitHub source, which has no GitHub App installation to build through.");
        }

        return new GithubAppSourceResult(
            GithubAppSourceLookup.Listed,
            new GithubAppSource(app.Uuid!, app.Name, InstallUrlFor(app)),
            $"Coolify lists the GitHub App {app.Name ?? app.Uuid}.");
    }

    public async Task<GithubAppRepositoryAccess> CanGithubAppReadAsync(
        ProviderCredentials credentials,
        string uuid,
        string repositoryFullName,
        CancellationToken cancellationToken)
    {
        var listing = await TryListGithubAppSourcesAsync(credentials, cancellationToken);
        if (listing.Apps is null)
        {
            return GithubAppRepositoryAccess.Unknown;
        }

        var app = listing.Apps.FirstOrDefault(a => string.Equals(a.Uuid, uuid.Trim(), StringComparison.Ordinal));
        if (app is null || IsBuiltInPublicSource(app))
        {
            // Listed in full and absent, or a source with no installation: Coolify cannot clone through it.
            return GithubAppRepositoryAccess.CannotRead;
        }

        if (app.Id is not { } id)
        {
            return GithubAppRepositoryAccess.Unknown;
        }

        var installation = await TryListInstallationRepositoriesAsync(
            CoolifyApiSupport.ParseSession(credentials), id, cancellationToken);
        if (installation is not { } repositories)
        {
            return GithubAppRepositoryAccess.Unknown;
        }

        if (repositories.Names.Any(name => string.Equals(name, repositoryFullName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return GithubAppRepositoryAccess.CanRead;
        }

        // One unpaged GET: a page that may have a successor cannot prove absence, and CannotRead
        // hard-blocks the create. An installation with more repositories than one page would otherwise
        // be refused for every repository past the first page (review of 6.7, 2026-12-11).
        return MayBeTruncated(repositories)
            ? GithubAppRepositoryAccess.Unknown
            : GithubAppRepositoryAccess.CannotRead;
    }

    public Task<ApplicationSourceRead> ReadApplicationSourceAsync(
        ProviderCredentials credentials,
        string applicationUuid,
        string githubAppUuid,
        CancellationToken cancellationToken) =>
        ReadApplicationSourceCoreAsync(credentials, applicationUuid, githubAppUuid, cancellationToken);

    /// <remarks>
    /// Coolify's <c>PATCH /applications/{uuid}</c> takes no <c>github_app_uuid</c> (it only picks the create
    /// endpoint), so an app made on another source cannot be moved through the API; this only reads which
    /// source it has, from Laravel's morph columns <c>source_type</c>/<c>source_id</c> (unverified live).
    /// </remarks>
    private async Task<ApplicationSourceRead> ReadApplicationSourceCoreAsync(
        ProviderCredentials credentials,
        string applicationUuid,
        string githubAppUuid,
        CancellationToken cancellationToken)
    {
        var listing = await TryListGithubAppSourcesAsync(credentials, cancellationToken);
        if (listing.Apps is null)
        {
            return new ApplicationSourceRead(ApplicationSourceMatch.Unknown, listing.Failure!);
        }

        var wanted = listing.Apps.FirstOrDefault(a => string.Equals(a.Uuid, githubAppUuid.Trim(), StringComparison.Ordinal));

        JsonElement body;
        try
        {
            var (status, read) = await ReadResourceAsync(
                CoolifyApiSupport.ParseSession(credentials), $"applications/{applicationUuid.Trim()}", cancellationToken);
            if (status != System.Net.HttpStatusCode.OK || read is not { } element || element.ValueKind != JsonValueKind.Object)
            {
                return new ApplicationSourceRead(ApplicationSourceMatch.Unknown, $"Coolify answered {(int)status} when asked for the app.");
            }

            body = element;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ApplicationSourceRead(ApplicationSourceMatch.Unknown, $"Coolify could not be asked for the app ({ex.GetType().Name}).");
        }

        var sourceType = ReadTaskString(body, "source_type");
        long? sourceId = body.TryGetProperty("source_id", out var rawId) ? rawId.ValueKind switch
        {
            JsonValueKind.Number when rawId.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(rawId.GetString(), out var parsed) => parsed,
            _ => null,
        } : null;

        if (string.IsNullOrWhiteSpace(sourceType) || sourceId is null)
        {
            return new ApplicationSourceRead(ApplicationSourceMatch.Unknown, "Coolify did not say which source the app builds from.");
        }

        if (!sourceType.EndsWith("GithubApp", StringComparison.Ordinal))
        {
            return new ApplicationSourceRead(ApplicationSourceMatch.Elsewhere, "a source that is not a GitHub App");
        }

        if (wanted?.Id is { } wantedId && wantedId == sourceId && !IsBuiltInPublicSource(wanted))
        {
            return new ApplicationSourceRead(ApplicationSourceMatch.ThatApp, $"the GitHub App {wanted.Name ?? wanted.Uuid}");
        }

        var actual = listing.Apps.FirstOrDefault(a => a.Id == sourceId);
        var name = actual is not null && IsBuiltInPublicSource(actual) || sourceId == 0
            ? "Coolify's Public GitHub source"
            : actual?.Name is { Length: > 0 } other ? $"the GitHub App \"{other}\"" : "another GitHub App";
        return new ApplicationSourceRead(ApplicationSourceMatch.Elsewhere, name);
    }

    /// <summary>GitHub's page sizes for installation repositories: 30 by default, 100 at most.</summary>
    private static readonly int[] GithubRepositoryPageSizes = [30, 100];

    /// <summary>
    /// Whether a repository listing may be only the first page of a longer one: fewer rows than the
    /// <c>total_count</c> GitHub reports, or (with no count) exactly a whole number of GitHub pages.
    /// </summary>
    private static bool MayBeTruncated(InstallationRepositories listing)
    {
        if (listing.TotalCount is { } total)
        {
            return listing.Names.Count < total;
        }

        var count = listing.Names.Count;
        return count > 0 && GithubRepositoryPageSizes.Any(size => count % size == 0);
    }

    private readonly record struct InstallationRepositories(IReadOnlyList<string> Names, int? TotalCount);

    /// <summary>
    /// The repositories a GitHub App's installation can read, by Coolify's numeric id; null when Coolify
    /// would not say. The shape (<c>{ repositories: [{ full_name }] }</c>) is from Coolify's source, and
    /// whether it pages past GitHub's first page is unverified against a live instance — hence
    /// <see cref="MayBeTruncated"/>.
    /// </summary>
    private async Task<InstallationRepositories?> TryListInstallationRepositoriesAsync(
        CoolifyApiSupport.CoolifySession session,
        long githubAppId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = CreateRequest(HttpMethod.Get, session, $"github-apps/{githubAppId}/repositories");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var listing = await response.Content.ReadFromJsonAsync<CoolifyGithubAppRepositories>(cancellationToken);
            if (listing?.Repositories is not { } rows)
            {
                return null;
            }

            var names = rows
                .Select(repository => repository.FullName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .ToList();
            return new InstallationRepositories(names, listing.TotalCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<(IReadOnlyList<CoolifyGithubAppSourceRow>? Apps, string? Failure)> TryListGithubAppSourcesAsync(
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            using var request = CreateRequest(HttpMethod.Get, session, "github-apps");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return (null, $"Coolify would not list its GitHub Apps ({(int)response.StatusCode}).");
            }

            var apps = await response.Content.ReadFromJsonAsync<List<CoolifyGithubAppSourceRow>>(cancellationToken);
            return apps is null
                ? (null, "Coolify answered the GitHub App listing with nothing.")
                : (apps.Where(app => !string.IsNullOrWhiteSpace(app.Uuid)).ToList(), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Only the type: an HttpRequestException's message names the host.
            return (null, $"Coolify's GitHub App listing could not be read ({ex.GetType().Name}).");
        }
    }

    private static bool IsBuiltInPublicSource(CoolifyGithubAppSourceRow app) => app.IsPublic == true || app.Id == 0;

    /// <summary>
    /// Where GitHub serves the app's install page: <c>{html_url}/apps/{slug}/installations/new</c> on
    /// github.com, <c>/github-apps/</c> on GitHub Enterprise. The slug is GitHub's for the name
    /// (lower case, every run of other characters one hyphen), which is right only while Coolify's name
    /// is the name the app has on GitHub; <c>Platform__GithubAppInstallUrl</c> overrides it.
    /// </summary>
    internal static string? InstallUrlFor(CoolifyGithubAppSourceRow app)
    {
        var slug = Slug(app.Name);
        if (slug.Length == 0)
        {
            return null;
        }

        var host = string.IsNullOrWhiteSpace(app.HtmlUrl) ? "https://github.com" : app.HtmlUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(host, UriKind.Absolute, out var hostUri) || hostUri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var path = string.Equals(hostUri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ? "apps" : "github-apps";
        return $"{host}/{path}/{slug}/installations/new";
    }

    private static string Slug(string? name)
    {
        var builder = new StringBuilder();
        var pendingHyphen = false;
        foreach (var character in (name ?? string.Empty).Trim().ToLowerInvariant())
        {
            if (character is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (pendingHyphen && builder.Length > 0)
                {
                    builder.Append('-');
                }

                builder.Append(character);
                pendingHyphen = false;
            }
            else
            {
                pendingHyphen = true;
            }
        }

        return builder.ToString();
    }

    /// <summary>A GitHub App as <c>GET /github-apps</c> lists it; <c>name</c> and <c>html_url</c> are unverified live.</summary>
    internal sealed class CoolifyGithubAppSourceRow
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        [JsonPropertyName("id")]
        public JsonElement RawId { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("is_public")]
        public bool? IsPublic { get; set; }

        [JsonIgnore]
        public long? Id => RawId.ValueKind switch
        {
            JsonValueKind.Number when RawId.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(RawId.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }
}
