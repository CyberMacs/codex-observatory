using OpenAIWorkTank.Bridge;
using OpenAIWorkTank.Codex;
using OpenAIWorkTank.Services;
using OpenAIWorkTank.App;
using OpenAIWorkTank.Observatory;

if (args is ["--version"])
{
    Console.WriteLine(ReleaseInfo.DisplayName);
    return 0;
}

var bridge = LocalBridge.Current;
var snapshot = QuotaSnapshot.Unavailable;
try
{
    using var client = new CodexAppServerClient(new LogService(headless: true), monitor: false,
        configuredExecutable: ObservatoryService.ConfiguredExecutable(AppPaths.Root));
    await client.StartAsync();
    snapshot = await client.RefreshAsync() ?? bridge.Fallback();
    if (snapshot.Status != "fresh") Console.Error.WriteLine("Fresh Codex quota measurement unavailable.");
}
catch (Exception)
{
    snapshot = bridge.Fallback();
    Console.Error.WriteLine("Fresh Codex quota measurement unavailable.");
}
Console.WriteLine(snapshot.Serialize());
return snapshot.Status switch { "fresh" => 0, "cached" => 2, _ => 3 };
