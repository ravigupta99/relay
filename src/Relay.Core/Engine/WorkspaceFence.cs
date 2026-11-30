namespace Relay.Core.Engine;

/// <summary>
/// The workspace sits inside the Relay clone (.local/workspace), and build tools search parent folders for their
/// settings. Without a fence, a target repository that lacks its own global.json or Directory.Build.props would build
/// with Relay's. These files stop each search at the workspace and change nothing else.
/// </summary>
public static class WorkspaceFence
{
    public static IReadOnlyDictionary<string, string> Files { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        // No settings: SDK selection (including Visual Studio's preview setting) is as if there were no global.json.
        ["global.json"] = "{ \"sdk\": {} }\n",
        ["Directory.Build.props"] = "<Project />\n",
        ["Directory.Build.targets"] = "<Project />\n",
        ["Directory.Packages.props"] = "<Project />\n",
        ["Directory.Build.rsp"] = "",
        ["Directory.Solution.props"] = "<Project />\n",
        ["Directory.Solution.targets"] = "<Project />\n",
        [".editorconfig"] = "root = true\n",
    };

    /// <summary>
    /// Writes the fence when the workspace is a folder inside <paramref name="cloneRoot"/>; elsewhere there is nothing to
    /// fence. A settings file already there with other content is the developer's and is left alone.
    /// </summary>
    public static bool Write(string workspace, string cloneRoot)
    {
        var full = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(cloneRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (full.Length <= root.Length || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var (name, content) in Files)
        {
            var path = Path.Combine(full, name);
            if (!File.Exists(path))
            {
                File.WriteAllText(path, content);
            }
        }

        return true;
    }
}
