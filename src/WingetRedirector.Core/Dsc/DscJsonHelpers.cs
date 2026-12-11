using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace WingetRedirector.Core.Dsc;

internal static class DscJsonHelpers
{
    private static readonly JsonDocumentOptions InputParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static JsonObject ParseInputObject(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new JsonObject();
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(rawJson, documentOptions: InputParseOptions);
        }
        catch (JsonException ex)
        {
            throw new DscException(DscExitCodes.InvalidInput, $"Invalid JSON input: {ex.Message}", ex);
        }

        if (node is not JsonObject obj)
        {
            throw new DscException(DscExitCodes.InvalidInput, "DSC resource input must be a JSON object.");
        }

        return obj;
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
                throw new DscException(
                    DscExitCodes.InvalidInput,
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
                throw new DscException(DscExitCodes.InvalidInput, "Failed to deserialize DSC resource input.");
            }

            return value;
        }
        catch (JsonException ex)
        {
            throw new DscException(DscExitCodes.InvalidInput, $"Invalid input property value: {ex.Message}", ex);
        }
    }

    public static JsonObject SerializeToObject<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        JsonNode? node = JsonSerializer.SerializeToNode(value, typeInfo);
        return node as JsonObject ?? new JsonObject();
    }

    public static bool DeepEquals(JsonNode? left, JsonNode? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is JsonObject leftObj && right is JsonObject rightObj)
        {
            return ObjectsEqual(leftObj, rightObj);
        }

        if (left is JsonArray leftArr && right is JsonArray rightArr)
        {
            if (leftArr.Count != rightArr.Count)
            {
                return false;
            }

            for (int i = 0; i < leftArr.Count; i++)
            {
                if (!DeepEquals(leftArr[i], rightArr[i]))
                {
                    return false;
                }
            }

            return true;
        }

        if (left is JsonValue leftVal && right is JsonValue rightVal)
        {
            return ValuesEqual(leftVal, rightVal);
        }

        return false;
    }

    private static bool ObjectsEqual(JsonObject left, JsonObject right)
    {
        var rightMap = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, JsonNode?> kvp in right)
        {
            rightMap[kvp.Key] = kvp.Value;
        }

        var leftKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, JsonNode?> kvp in left)
        {
            leftKeys.Add(kvp.Key);
            rightMap.TryGetValue(kvp.Key, out JsonNode? rightValue);
            if (!DeepEquals(kvp.Value, rightValue))
            {
                return false;
            }
        }

        foreach (KeyValuePair<string, JsonNode?> kvp in right)
        {
            if (leftKeys.Contains(kvp.Key))
            {
                continue;
            }

            if (kvp.Value is not null)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValuesEqual(JsonValue left, JsonValue right)
    {
        JsonElement leftEl = JsonSerializer.SerializeToElement(left, DscJsonContext.Default.JsonNode);
        JsonElement rightEl = JsonSerializer.SerializeToElement(right, DscJsonContext.Default.JsonNode);

        if (leftEl.ValueKind != rightEl.ValueKind)
        {
            return false;
        }

        return leftEl.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => true,
            JsonValueKind.True or JsonValueKind.False => leftEl.GetBoolean() == rightEl.GetBoolean(),
            JsonValueKind.String => string.Equals(leftEl.GetString(), rightEl.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => leftEl.TryGetDecimal(out decimal ld) && rightEl.TryGetDecimal(out decimal rd)
                ? ld == rd
                : leftEl.GetDouble().Equals(rightEl.GetDouble()),
            _ => string.Equals(leftEl.GetRawText(), rightEl.GetRawText(), StringComparison.Ordinal),
        };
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
            if (!DeepEquals(desiredVal, actualVal))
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
