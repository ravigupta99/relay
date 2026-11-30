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
}
