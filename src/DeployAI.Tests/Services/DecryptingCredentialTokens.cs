using DeployAI.Api.Services;
using DeployAI.Core.Security;
using DeployAI.Data.Entities;

namespace DeployAI.Tests.Services;

/// <summary>
/// The credential resolver for tests that seed a connection with a test encryption: decrypts the
/// stored token as the real resolver does for a connection the user brought. Since plan item 6.1 every
/// caller reads a connection through <see cref="IProviderCredentialTokenService"/>, so tests that used to
/// stub <c>IEncryptionService.Decrypt</c> keep doing so and get the same answer through here.
/// </summary>
internal sealed class DecryptingCredentialTokens(IEncryptionService encryption) : IProviderCredentialTokenService
{
    public Task<string> GetTokenAsync(ProviderCredential credential, CancellationToken cancellationToken) =>
        Task.FromResult(encryption.Decrypt(credential.TokenEncrypted));
}
