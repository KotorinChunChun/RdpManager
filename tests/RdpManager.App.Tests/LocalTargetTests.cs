using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyLocalTarget(string directory)
    {
        var matcher = new LocalRdpTarget();
        var local = new Profile { Name = "Test", Host = Environment.MachineName.ToLowerInvariant(), Group = "QA" };
        var remote = new Profile { Name = "Remote", Host = "other.example.test" };
        Require(matcher.Matches(local) && matcher.Matches(local with { Host = local.Host + "." }), "PC name");
        foreach (string host in new[] { "localhost", "127.0.0.1", "::1", "::ffff:127.0.0.1" })
            Require(matcher.Matches(local with { Host = host }), "Loopback");
        Require(!matcher.Matches(remote) && matcher.Matches(remote, "127.0.0.1, ::1") &&
            !matcher.Matches(remote, "127.0.0.1, 192.0.2.8") &&
            !matcher.Matches(local with { GatewayHost = "gateway.example.test" }) &&
            !matcher.Matches(local with { Port = 10001 }), "Other destination");
        var store = new ProfileStore(Path.Combine(directory, "self", "profiles.json"));
        store.Save([local, remote]);
        using var form = new MainForm(store, isTest: true);
        form.CreateControl();
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        T Field<T>(string name) => (T)typeof(MainForm).GetField(name, flags)!.GetValue(form)!;
        object? Call(string name, params object?[] args) => typeof(MainForm).GetMethod(name, flags)!.Invoke(form, args);
        foreach (var tree in new[] { "_profileNodes", "_allProfileNodes" })
        {
            var nodes = Field<Dictionary<Guid, TreeNode>>(tree);
            Require(nodes[local.Id].Text == "【自端末】Test" && nodes[remote.Id].Text == remote.Name, tree);
        }
        Require((string?)Call("CatalogValue", Call("GetTreeEntry", local), "name") == "【自端末】Test", "List");
        ((Task)Call("OpenManagedAsync", local, null, false, null, false, false, null)!).GetAwaiter().GetResult();
        Require(Field<Label>("_failureMessage").Text.Contains(LocalRdpTarget.Message) &&
            Field<Dictionary<Guid, SessionWindow>>("_active").Count == 0, "Managed preflight");
        Field<Label>("_failureMessage").Text = "";
        Call("OpenOfficial", local);
        Require(Field<Label>("_failureMessage").Text.Contains(LocalRdpTarget.Message), "External preflight");
    }
}
