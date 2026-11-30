using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Relay.Core.Config;

/// <summary>Loads defaults.yaml plus the developer's relay.yaml. Maps merge key by key; lists and values are replaced.</summary>
public static class ConfigLoader
{
    public const string EnvironmentVariable = "RELAY_CONFIG";

    private static readonly IDeserializer Reader = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    private static readonly ISerializer Writer = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    /// <summary>
    /// Relay's own state folder: .local in the Relay clone (git-ignored). Developers run Relay from their clone, so its
    /// workspace, run reports and Copilot profile stay in one place next to the code instead of in the user profile.
    /// </summary>
    public static string LocalStateDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Path.Exists(Path.Combine(dir.FullName, ".git")))
            {
                return Path.Combine(dir.FullName, ".local");
            }
        }

        return Path.Combine(AppContext.BaseDirectory, ".local");
    }

    /// <summary>relay.yaml location: --config, then RELAY_CONFIG, then .local/relay.yaml in the Relay clone.</summary>
    public static string UserConfigPath(string? explicitPath) =>
        explicitPath
        ?? Environment.GetEnvironmentVariable(EnvironmentVariable)
        ?? Path.Combine(LocalStateDirectory(), "relay.yaml");

    /// <summary>Loads the built-in defaults from the Relay install folder, then the developer's file on top.</summary>
    public static RelayConfig Load(string userConfigPath) =>
        Load([Path.Combine(AppContext.BaseDirectory, "config", "defaults.yaml"), userConfigPath]);

    public static RelayConfig Load(IEnumerable<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var merged = new Dictionary<object, object?>();
        var paths = files.Where(File.Exists).ToList();
        foreach (var file in paths)
        {
            object? layer;
            try
            {
                layer = Reader.Deserialize<object?>(File.ReadAllText(file));
            }
            catch (YamlException ex)
            {
                throw new InvalidOperationException($"{file} is not valid YAML: {ex.Message}", ex);
            }

            if (layer is Dictionary<object, object?> map)
            {
                if (map.TryGetValue("stages", out var stages) && stages is List<object?>)
                {
                    throw new InvalidOperationException(
                        $"{file}: 'stages' is now a map of stage id to settings (enabled, approval, with), not a list. "
                        + "Stages always run in Relay's order; see config/defaults.yaml.");
                }

                Merge(merged, map);
            }
        }

        RelayConfig config;
        try
        {
            config = Reader.Deserialize<RelayConfig>(Writer.Serialize(merged)) ?? new RelayConfig();
        }
        catch (YamlException ex)
        {
            throw new InvalidOperationException(
                $"Invalid Relay config ({string.Join(", ", paths)}): {(ex.InnerException ?? ex).Message} Compare with config/defaults.yaml.", ex);
        }

        // YamlDotNet replaces the dictionaries and drops their case-insensitive comparers, so rebuild them.
        config.Profiles = new(config.Profiles, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, profile) in config.Profiles)
        {
            profile.Name = name;
        }

        config.Stages = config.Stages.ToDictionary(p => p.Key, p => p.Value ?? new StageDefinition(), StringComparer.OrdinalIgnoreCase);
        foreach (var (id, stage) in config.Stages)
        {
            stage.Id = id;
            stage.With = new(stage.With, StringComparer.OrdinalIgnoreCase);
        }

        return config;
    }

    private static void Merge(Dictionary<object, object?> target, Dictionary<object, object?> source)
    {
        foreach (var (sourceKey, value) in source)
        {
            // Keys match case-insensitively, like the config they bind to; the earlier layer's spelling is kept.
            var key = target.Keys.FirstOrDefault(k => string.Equals(k.ToString(), sourceKey.ToString(), StringComparison.OrdinalIgnoreCase)) ?? sourceKey;
            var existing = target.GetValueOrDefault(key);

            // An empty entry such as "clarify:" keeps the defaults instead of erasing them.
            if (value is null && existing is Dictionary<object, object?>)
            {
                continue;
            }

            if (value is Dictionary<object, object?> sourceMap && existing is Dictionary<object, object?> targetMap)
            {
                Merge(targetMap, sourceMap);
            }
            else
            {
                target[key] = value;
            }
        }
    }
}
