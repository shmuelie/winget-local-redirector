using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Shmuelie.Dsc.Hosting;

namespace WingetRedirector.Core.Dsc;

internal static class DscJsonHelpers
{
    public static JsonObject ParseInputElement(JsonElement? properties)
    {
        if (properties is null || properties.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return new JsonObject();
        }

        if (properties.Value.ValueKind != JsonValueKind.Object)
        {
            throw new DscResourceInputException("DSC resource input must be a JSON object.");
        }

        JsonNode? node = JsonNode.Parse(properties.Value.GetRawText());
        if (node is not JsonObject obj)
        {
            throw new DscResourceInputException("DSC resource input must be a JSON object.");
        }

        return obj;
    }

    public static JsonElement ToJsonElement(JsonObject obj)
        => JsonSerializer.SerializeToElement(obj, DscJsonContext.Default.JsonObject);

    public static (string ConfigPath, bool EchoConfigPath) ResolveConfigPath(
        JsonObject rawInput,
        string defaultConfigPath)
    {
        foreach (KeyValuePair<string, JsonNode?> kvp in rawInput)
        {
            if (kvp.Key.Equals("ConfigPath", StringComparison.OrdinalIgnoreCase))
            {
                if (kvp.Value is null)
                {
                    break;
                }

                if (kvp.Value is JsonValue val && val.TryGetValue(out string? path) && !string.IsNullOrWhiteSpace(path))
                {
                    return (Environment.ExpandEnvironmentVariables(path.Trim()), true);
                }

                throw new DscResourceInputException("Property 'ConfigPath' must be a non-empty string.");
            }
        }

        return (defaultConfigPath, false);
    }

    public static JsonObject CanonicalizeInputKeys<T>(JsonObject rawInput, JsonTypeInfo<T> typeInfo)
    {
        Dictionary<string, string> allowed = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonPropertyInfo prop in typeInfo.Properties)
        {
            allowed[prop.Name] = prop.Name;
        }

        var canonical = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> kvp in rawInput)
        {
            if (!allowed.TryGetValue(kvp.Key, out string? canonicalName))
            {
                throw new DscResourceInputException(
                    $"Unknown property '{kvp.Key}' for resource type '{typeInfo.Type.Name}'.");
            }

            canonical[canonicalName] = kvp.Value?.DeepClone();
        }

        return canonical;
    }

    public static T DeserializeOrThrow<T>(JsonObject input, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            T? value = JsonSerializer.Deserialize(input, typeInfo);
            if (value is null)
            {
                throw new DscResourceInputException("Failed to deserialize DSC resource input.");
            }

            return value;
        }
        catch (JsonException ex)
        {
            throw new DscResourceInputException($"Invalid input property value: {ex.Message}", ex);
        }
    }

    public static JsonObject SerializeToObject<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        JsonNode? node = JsonSerializer.SerializeToNode(value, typeInfo);
        return node as JsonObject ?? new JsonObject();
    }

    public static List<string> ComputeDiff(
        JsonObject desiredNormalized,
        JsonObject actualNormalized,
        IReadOnlySet<string> specifiedKeys,
        IReadOnlySet<string> ignoredKeys)
    {
        List<string> diff = [];
        foreach (string key in specifiedKeys)
        {
            if (ignoredKeys.Contains(key))
            {
                continue;
            }

            desiredNormalized.TryGetPropertyValue(key, out JsonNode? desiredVal);
            actualNormalized.TryGetPropertyValue(key, out JsonNode? actualVal);
            if (!DscFileUtilities.JsonNodeDeepEquals(desiredVal, actualVal))
            {
                diff.Add(key);
            }
        }

        return diff;
    }

    public static void SetOrRemoveCaseInsensitive(JsonObject target, string canonicalKey, JsonNode? value)
    {
        string? existingKey = null;
        foreach (KeyValuePair<string, JsonNode?> kvp in target)
        {
            if (kvp.Key.Equals(canonicalKey, StringComparison.OrdinalIgnoreCase))
            {
                existingKey = kvp.Key;
                break;
            }
        }

        if (existingKey is not null && !existingKey.Equals(canonicalKey, StringComparison.Ordinal))
        {
            target.Remove(existingKey);
        }

        if (value is null)
        {
            target.Remove(canonicalKey);
        }
        else
        {
            target[canonicalKey] = value.DeepClone();
        }
    }

    public static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static string? NormalizeOrganization(string? org)
    {
        if (string.IsNullOrWhiteSpace(org))
        {
            return null;
        }

        return org.Trim().TrimEnd('/');
    }

    public static string NormalizeManifestRootPath(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return "/";
        }

        string normalized = rootPath.Trim().Replace('\\', '/');
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        normalized = normalized.TrimEnd('/');
        return normalized.Length == 0 ? "/" : normalized;
    }

    public static bool EqualsOptionalIgnoreCase(string? left, string? right)
        => string.Equals(NormalizeOptional(left), NormalizeOptional(right), StringComparison.OrdinalIgnoreCase);

    public static bool EqualsOrgIgnoreCase(string? left, string? right)
        => string.Equals(NormalizeOrganization(left), NormalizeOrganization(right), StringComparison.OrdinalIgnoreCase);
}
