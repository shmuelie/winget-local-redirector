using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Shmuelie.Dsc.Hosting;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Dsc;

public sealed class ConfigDocument
{
    public required JsonObject Root { get; init; }
    public required JsonObject RedirectorNode { get; init; }
    public required string RedirectorKeyName { get; init; }
    public required RedirectorOptions Options { get; init; }
}

public sealed class ConfigFileStore
{
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly RedirectorOptionsValidator Validator = new();

    public static ConfigDocument Load(string configPath)
    {
        string fullPath = Path.GetFullPath(configPath);
        if (!File.Exists(fullPath))
        {
            var redirectorNode = new JsonObject();
            var root = new JsonObject { [RedirectorOptions.SectionName] = redirectorNode };
            return new ConfigDocument
            {
                Root = root,
                RedirectorNode = redirectorNode,
                RedirectorKeyName = RedirectorOptions.SectionName,
                Options = new RedirectorOptions(),
            };
        }

        string text;
        try
        {
            text = File.ReadAllText(fullPath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Failed to read configuration file '{fullPath}': {ex.Message}", ex);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            var redirectorNode = new JsonObject();
            var root = new JsonObject { [RedirectorOptions.SectionName] = redirectorNode };
            return new ConfigDocument
            {
                Root = root,
                RedirectorNode = redirectorNode,
                RedirectorKeyName = RedirectorOptions.SectionName,
                Options = new RedirectorOptions(),
            };
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(text, documentOptions: ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new IOException($"Configuration file '{fullPath}' contains invalid JSON: {ex.Message}", ex);
        }

        if (parsed is not JsonObject rootObj)
        {
            throw new IOException($"Configuration file '{fullPath}' root must be a JSON object.");
        }

        string sectionKey = RedirectorOptions.SectionName;
        JsonObject? existingSection = null;
        foreach (KeyValuePair<string, JsonNode?> kvp in rootObj)
        {
            if (kvp.Key.Equals(RedirectorOptions.SectionName, StringComparison.OrdinalIgnoreCase))
            {
                sectionKey = kvp.Key;
                existingSection = kvp.Value as JsonObject;
                break;
            }
        }

        if (existingSection is null)
        {
            existingSection = new JsonObject();
            rootObj[sectionKey] = existingSection;
        }

        RedirectorOptions options = DeserializeOptions(existingSection, fullPath);
        return new ConfigDocument
        {
            Root = rootObj,
            RedirectorNode = existingSection,
            RedirectorKeyName = sectionKey,
            Options = options,
        };
    }

    public static TResult Mutate<TResult>(
        string configPath,
        Func<ConfigDocument, (bool ShouldSave, TResult Result)> action,
        bool whatIf = false)
    {
        string fullPath = Path.GetFullPath(configPath);
        string mutexName = BuildMutexName(fullPath);

        using var mutex = new Mutex(initiallyOwned: false, mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(15));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                throw new IOException($"Timed out acquiring lock for configuration file '{fullPath}'.");
            }

            ConfigDocument doc = Load(fullPath);
            (bool shouldSave, TResult result) = action(doc);
            if (shouldSave)
            {
                RedirectorOptions candidate = DeserializeOptions(doc.RedirectorNode, fullPath);
                ValidateOptions(candidate);
                if (!whatIf)
                {
                    SaveAtomically(fullPath, doc.Root);
                }
            }

            return result;
        }
        finally
        {
            if (acquired)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    public static RedirectorOptions DeserializeOptions(JsonObject redirectorNode, string sourceLabel)
    {
        try
        {
            return JsonSerializer.Deserialize(redirectorNode, DscJsonContext.Default.RedirectorOptions)
                ?? new RedirectorOptions();
        }
        catch (JsonException ex)
        {
            throw new DscResourceInputException(
                $"Failed to parse Redirector configuration from '{sourceLabel}': {ex.Message}",
                ex);
        }
    }

    public static void ValidateOptions(RedirectorOptions options)
    {
        ValidateOptionsResult validation = Validator.Validate(name: null, options);
        if (validation.Failed)
        {
            string message = validation.Failures is not null
                ? string.Join("; ", validation.Failures)
                : validation.FailureMessage ?? "Configuration validation failed.";
            throw new DscResourceInputException($"Invalid Redirector configuration: {message}");
        }
    }

    private static void SaveAtomically(string fullPath, JsonObject root)
    {
        try
        {
            string json = JsonSerializer.Serialize(root, DscIndentedJsonContext.Default.JsonObject);
            DscFileUtilities.WriteAllTextUtf8NoBomAtomic(fullPath, json + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Failed to write configuration file '{fullPath}': {ex.Message}", ex);
        }
    }

    private static string BuildMutexName(string fullPath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        return $"Local\\WingetLocalRedirector.Config.{Convert.ToHexString(hash.AsSpan(0, 8))}";
    }
}
