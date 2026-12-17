using System.Text.Json;
using StrawberryShake.Serialization;

namespace DeployAI.Providers.Railway;

/// <summary>
/// Serializer for Railway's <c>EnvironmentVariables</c> scalar: a JSON object of name to value.
/// </summary>
/// <remarks>
/// Strawberry Shake ignores the <c>scalars</c> map in <c>.graphqlrc.json</c> and falls back to a
/// plain string serializer for any scalar it does not know, so the generated client carries this
/// scalar as a <c>string</c>. On the way out that would send <c>"{\"KEY\":\"v\"}"</c> -- a JSON
/// string where Railway expects an object -- so <c>variableCollectionUpsert</c>, the first
/// operation to send this scalar as input, would be refused. This formats the runtime string (JSON
/// object text) as the object itself; reading responses stays the plain string the callers parse.
/// </remarks>
internal sealed class RailwayEnvironmentVariablesSerializer
    : ILeafValueParser<string, string>, IInputValueFormatter
{
    public const string ScalarName = "EnvironmentVariables";

    public string TypeName => ScalarName;

    public string Parse(string serializedValue) => serializedValue;

    public object? Format(object? runtimeValue)
    {
        if (runtimeValue is null)
        {
            return null;
        }

        if (runtimeValue is not string json)
        {
            throw new FormatException(
                $"The {ScalarName} serializer expects JSON object text, not {runtimeValue.GetType().Name}.");
        }

        var variables = JsonSerializer.Deserialize<Dictionary<string, string?>>(json)
            ?? throw new FormatException($"The {ScalarName} value must be a JSON object.");

        // The request writer emits a sequence of key/value pairs as a JSON object.
        return variables
            .Select(entry => new KeyValuePair<string, object?>(entry.Key, entry.Value))
            .ToList();
    }
}
