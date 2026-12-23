using System.IO;
using System.Text.Json.Nodes;

namespace RapierProxy;

internal static class AppRouting
{
    public static bool IsMode(string? mode) => mode is "all" or "only" or "exclude";

    public static bool IsExecutable(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
        path.IndexOfAny([',', '\r', '\n', '\0']) < 0;

    public static JsonArray Rules(string mode, IReadOnlyList<string> apps, string executable)
    {
        var rules = new JsonArray();
        if (mode == "only")
        {
            if (IsExecutable(executable)) rules.Add($"PROCESS-PATH,{executable},Rapier");
            else rules.Add("PROCESS-NAME,RapierProxy.exe,Rapier");
        }
        if (mode is "only" or "exclude")
        {
            var destination = mode == "only" ? "Rapier" : "DIRECT";
            foreach (var app in apps.Where(IsExecutable).Distinct(StringComparer.OrdinalIgnoreCase))
                rules.Add($"PROCESS-PATH,{app},{destination}");
        }
        rules.Add(mode == "only" ? "MATCH,DIRECT" : "MATCH,Rapier");
        return rules;
    }
}
