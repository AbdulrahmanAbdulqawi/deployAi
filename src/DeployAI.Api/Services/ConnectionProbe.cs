using DeployAI.Core.Exceptions;

namespace DeployAI.Api.Services;

/// <summary>
/// Asks a provider whether the details someone just typed work, and keeps "nothing answered there" apart
/// from "it said no".
/// </summary>
/// <remarks>
/// A mistyped address is the likeliest mistake on the Connections page, and it arrived as an unhandled
/// exception: "Something went wrong on our side. Try again in a moment", or for a slow one "large
/// repositories can take several minutes". Both send a person to wait for a fault that is in what they typed.
/// </remarks>
internal static class ConnectionProbe
{
    public const string UnreachableCode = "connection_unreachable";

    public static async Task<bool> AskAsync(Func<Task<bool>> validate, string unreachableMessage, CancellationToken cancellationToken)
    {
        try
        {
            return await validate();
        }
        catch (Exception ex) when (
            ex is HttpRequestException or TimeoutException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new DeployAIException(UnreachableCode, unreachableMessage);
        }
    }
}
