using System.Reflection;

namespace OpenAIWorkTank.App;

public static class ReleaseInfo
{
    private static readonly Assembly ThisAssembly = typeof(ReleaseInfo).Assembly;

    public static string Version { get; } = ThisAssembly.GetName().Version!.ToString(3);
    public static string DisplayName { get; } = ThisAssembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product;
    public static string ShortName { get; } = $"Codex Observatory v{Version}";
}
