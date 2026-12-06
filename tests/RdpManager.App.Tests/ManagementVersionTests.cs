using System.IO.Pipes;
using System.Text.Json;
using KotorinToys.Integration;
using RdpManager;

internal static partial class Program
{
    private static int VerifyManagementVersion(string expectedVersion)
    {
        string id = "rdp-manager-version-test-" + Guid.NewGuid().ToString("N");
        using var window = new Form();
        using var endpoint = new ManagementEndpoint(id, window, () => { }, () => { });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var response = Task.Run(async () =>
        {
            using var pipe = new NamedPipeClientStream(".", ManagementEndpoint.PipeName(id), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync("status".AsMemory(), timeout.Token);
            return await reader.ReadLineAsync(timeout.Token);
        });
        While(() => !response.IsCompleted, 9000);
        Require(response.IsCompleted, "Management IPC did not respond.");
        using var json = JsonDocument.Parse(response.GetAwaiter().GetResult() ?? "");
        var reply = json.RootElement;
        Require(reply.GetProperty("protocolVersion").GetInt32() == 2 &&
                reply.GetProperty("pid").GetInt32() == Environment.ProcessId &&
                reply.GetProperty("ready").GetBoolean(),
            "Management IPC did not return a ready response for this process.");
        string? reportedVersion = reply.GetProperty("version").GetString();
        Require(reportedVersion == expectedVersion,
            $"Management IPC reported {reportedVersion} instead of {expectedVersion} ({typeof(ManagementEndpoint).Assembly.GetName()}).");
        Require(WindowTitle.Create() == $"RdpManager - ver {expectedVersion}",
            "The title did not match the management version.");
        Console.WriteLine($"PASS Management IPC and title {expectedVersion}");
        return 0;
    }
}
