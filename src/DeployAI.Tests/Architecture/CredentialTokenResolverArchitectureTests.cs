using System.Text.RegularExpressions;

namespace DeployAI.Tests.Architecture;

/// <summary>
/// A stored connection becomes a URL and token in one place: <c>IProviderCredentialTokenService</c>
/// (plan item 6.1).
/// </summary>
/// <remarks>
/// A connection to DeployAt's own servers stores no secret — its <c>TokenEncrypted</c> is empty, and
/// the resolver answers it with the operator's Coolify from configuration. Before 6.1, sixteen call
/// sites decrypted <c>credential.TokenEncrypted</c> themselves. Each of them, handed a platform
/// connection, decrypts an empty array and fails, or — had the token been copied into every row to
/// keep them working — puts the operator token in reach of every user's database row. So the shape
/// itself fails here: decrypting a credential's <c>TokenEncrypted</c> anywhere but the resolver. A new
/// call site cannot bypass the resolver without editing this test and saying why in review.
/// <para>
/// A user's GitHub token (<c>GitHubTokenEncrypted</c>) and the project's own env store are not
/// provider connections and are not matched.
/// </para>
/// </remarks>
public class CredentialTokenResolverArchitectureTests
{
    private const string Resolver = "src/DeployAI.Api/Services/ProviderCredentialTokenService.cs";

    private static readonly string[] SourceProjects =
        ["src/DeployAI.Api", "src/DeployAI.Infrastructure", "src/DeployAI.Providers", "src/DeployAI.Core"];

    /// <summary>
    /// Any read of <c>TokenEncrypted</c>: writing it (an assignment or an initializer) is the only other use.
    /// A decrypt one step removed (a local, a <c>Select</c>) is still a read here; <c>GitHubTokenEncrypted</c>
    /// has no word boundary before <c>Token</c>.
    /// </summary>
    private static readonly Regex DecryptOfCredentialToken =
        new(@"\bTokenEncrypted\b(?!\s*=(?!=))", RegexOptions.CultureInvariant);

    [Fact]
    public void OnlyTheResolver_DecryptsAStoredConnectionsToken()
    {
        var root = LayoutAnswerArchitectureTests.RepositoryRoot();
        var offenders = new List<string>();
        foreach (var path in SourceProjects
                     .Select(p => Path.Combine(root, p))
                     .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
                     .Where(f => !f.Replace('\\', '/').Contains("/obj/", StringComparison.Ordinal)
                                 && !f.Replace('\\', '/').Contains("/bin/", StringComparison.Ordinal)))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (relative == Resolver)
            {
                continue;
            }

            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
                {
                    continue;
                }

                if (DecryptOfCredentialToken.IsMatch(lines[i]))
                {
                    offenders.Add($"{relative}:{i + 1}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "A stored connection's token was decrypted outside IProviderCredentialTokenService. A platform " +
            "connection stores no token, so only the resolver can answer it. Call " +
            "IProviderCredentialTokenService.GetTokenAsync instead:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>The scan is only worth something if it would see the shape it bans.</summary>
    [Theory]
    [InlineData("var token = _encryption.Decrypt(credential.TokenEncrypted);")]
    [InlineData("new ProviderCredentials(_encryption.Decrypt(credentials[0].TokenEncrypted))")]
    [InlineData("encryption.Decrypt( target.Credential!.TokenEncrypted )")]
    // The review's bypasses: the bytes taken first, decrypted a line later.
    [InlineData("var stored = credential.TokenEncrypted;")]
    [InlineData(".Select(c => c.TokenEncrypted)")]
    [InlineData("if (credential.TokenEncrypted == null)")]
    public void TheScan_RecognisesADecryptOfAConnectionToken(string line) =>
        Assert.Matches(DecryptOfCredentialToken, line);

    [Theory]
    [InlineData("return _encryption.Decrypt(user.GitHubTokenEncrypted);")]
    [InlineData("credential.TokenEncrypted = _encryption.Encrypt(token);")]
    [InlineData("TokenEncrypted = [],")]
    [InlineData("existing.TokenEncrypted=bytes;")]
    public void TheScan_IgnoresAGitHubTokenAndAnEncrypt(string line) =>
        Assert.DoesNotMatch(DecryptOfCredentialToken, line);
}
