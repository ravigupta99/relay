using Relay.Core.Engine;

namespace Relay.Core.Tests;

/// <summary>Target repositories cloned into .local/workspace must not build with Relay's own settings.</summary>
[TestClass]
public sealed class WorkspaceFenceTests
{
    // Files that build and editor tools look for in parent folders.
    private static readonly string[] SearchedUpward =
    [
        "global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Build.rsp",
        "Directory.Solution.props", "Directory.Solution.targets", ".editorconfig", "nuget.config",
    ];

    [TestMethod]
    public void EverySettingsFileAtRelaysRoot_IsFencedOffFromTheWorkspace()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Path.Exists(Path.Combine(root.FullName, ".git")))
        {
            root = root.Parent ?? throw new AssertInconclusiveException("Not running from a Relay clone.");
        }

        var unfenced = SearchedUpward
            .Where(name => File.Exists(Path.Combine(root.FullName, name)) && !WorkspaceFence.Files.ContainsKey(name))
            .ToList();
        Assert.IsEmpty(unfenced,
            $"{string.Join(", ", unfenced)} at Relay's root would apply to target repositories in .local/workspace. "
            + "Add a neutral copy to WorkspaceFence.Files; NuGet merges every nuget.config up the tree and cannot be fenced, so keep Relay's feeds elsewhere.");

        var workspace = Path.Combine(root.FullName, ".local", "fence-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            Assert.IsTrue(WorkspaceFence.Write(workspace, root.FullName));
            Assert.IsFalse(WorkspaceFence.Write(Path.GetTempPath(), root.FullName), "a workspace outside the clone needs no fence");
            Assert.IsFalse(WorkspaceFence.Write(root.FullName, root.FullName), "the clone itself is never overwritten");
            foreach (var name in WorkspaceFence.Files.Keys)
            {
                Assert.IsTrue(File.Exists(Path.Combine(workspace, name)), name);
            }
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }
}
