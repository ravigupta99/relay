using Relay.Core.Config;

namespace Relay.Core.Tests;

/// <summary>relay.yaml layered over the shipped defaults, including files written for an older Relay.</summary>
[TestClass]
public sealed class ConfigTests
{
    [TestMethod]
    public void UserConfig_MergesOverDefaults_AndOldShapesFailWithAClearMessage()
    {
        var file = Path.Combine(Path.GetTempPath(), $"relay-config-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(file, "stages:\n  clarify:\n  Review:\n    with:\n      Fix_Cycles: '5'\n");
            var config = ConfigLoader.Load(file);
            Assert.IsTrue(config.Stages["CLARIFY"].Enabled, "An empty entry keeps the defaults.");
            Assert.AreEqual(3, config.Stages["clarify"].Setting("max_rounds", 0));
            Assert.AreEqual(5, config.Stages["review"].Setting("fix_cycles", 0));
            Assert.IsTrue(config.Stages["review"].Enabled);
            Assert.IsTrue(config.Profiles.ContainsKey("DEFAULT"));

            File.WriteAllText(file, "stages:\n  - id: intake\n");
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => ConfigLoader.Load(file)).Message, "not a list");

            File.WriteAllText(file, "policies:\n  outbound_messages: Send\n");
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => ConfigLoader.Load(file)).Message, "Invalid Relay config");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public void RunSavedWhileWaitingForTheRemovedApprovalGate_StillLoads()
    {
        var root = Directory.CreateTempSubdirectory("relay-runstore-").FullName;
        try
        {
            var store = new Runs.RunStore(root);
            Directory.CreateDirectory(store.RunDirectory("wi-1"));
            File.WriteAllText(Path.Combine(store.RunDirectory("wi-1"), "run.json"),
                """{ "RunId": "wi-1", "Status": "AwaitingApproval", "Invocations": [ { "Outcome": "AwaitingApproval" } ], "Approvals": [ { "Stage": "publish" } ] }""");
            Assert.AreEqual("wi-1", store.TryLoad("wi-1")!.RunId);

            File.WriteAllText(Path.Combine(store.RunDirectory("wi-1"), "run.json"), """{ "RunId": "wi-1", "Status": "Exploded" }""");
            StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => store.TryLoad("wi-1")).Message, "cannot be read by this version");
        }
        finally
        {
            Engine.RelayEngine.TryDelete(root);
        }
    }
}
