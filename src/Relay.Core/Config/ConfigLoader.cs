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

    /// <summary>relay.yaml location: --config, then RELAY_CONFIG, then ~/.relay/relay.yaml.</summary>
    public static string UserConfigPath(string? explicitPath) =>
        explicitPath
        ?? Environment.GetEnvironmentVariable(EnvironmentVariable)
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".relay", "relay.yaml");

    /// <summary>Loads the built-in defaults from the Relay install folder, then the developer's file on top.</summary>
    public static RelayConfig Load(string userConfigPath) =>
        Load([Path.Combine(AppContext.BaseDirectory, "config", "defaults.yaml"), userConfigPath]);

    public static RelayConfig Load(IEnumerable<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var merged = new Dictionary<object, object?>();
        foreach (var file in files.Where(File.Exists))
        {
            if (Reader.Deserialize<object?>(File.ReadAllText(file)) is Dictionary<object, object?> layer)
            {
                Merge(merged, layer);
            }
        }

        var config = Reader.Deserialize<RelayConfig>(Writer.Serialize(merged)) ?? new RelayConfig();
        foreach (var (name, profile) in config.Profiles)
        {
            profile.Name = name;
        }

        return config;
    }

    private static void Merge(Dictionary<object, object?> target, Dictionary<object, object?> source)
    {
        foreach (var (key, value) in source)
        {
            if (value is Dictionary<object, object?> sourceMap
                && target.TryGetValue(key, out var existing)
                && existing is Dictionary<object, object?> targetMap)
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
