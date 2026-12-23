using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RapierProxy;

internal static class SiteRouting
{
    public static bool IsDomain(string value) => value.Length <= 253 &&
        Regex.IsMatch(value, @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant);

    public static bool Active(string mode, IReadOnlyList<string> sites) =>
        mode != "all" && sites.Count > 0;

    public static JsonArray Rules(JsonArray applications, string appMode, string mode, IReadOnlyList<string> sites)
    {
        var domains = sites.Where(IsDomain).Distinct(StringComparer.Ordinal).ToArray();
        if (!Active(mode, domains)) return applications;

        // These two destinations are used only by RapierProxy's connection check.
        var rules = new JsonArray(
            "AND,((PROCESS-NAME,RapierProxy.exe),(DOMAIN,cp.cloudflare.com)),Rapier",
            "AND,((PROCESS-NAME,RapierProxy.exe),(DOMAIN,www.gstatic.com)),Rapier");
        if (mode == "exclude")
        {
            foreach (var domain in domains) rules.Add($"DOMAIN-SUFFIX,{domain},DIRECT");
        }
        else if (mode == "only" && appMode == "only")
        {
            // Either allowlist can select the tunnel. Unmatched sites fall through
            // to PROCESS-PATH and finally MATCH,DIRECT.
            foreach (var domain in domains) rules.Add($"DOMAIN-SUFFIX,{domain},Rapier");
        }
        else if (mode == "only")
        {
            var siteMatches = string.Join(",", domains.Select(domain => $"(DOMAIN-SUFFIX,{domain})"));
            rules.Add(domains.Length == 1
                ? $"NOT,({siteMatches}),DIRECT"
                : $"NOT,((OR,({siteMatches}))),DIRECT");
        }
        foreach (var rule in applications) rules.Add(rule?.DeepClone());
        return rules;
    }
}
