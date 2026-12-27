using System.Text.Json;
using System.Text.Json.Nodes;

namespace FrogPlug.Core;

public sealed record XrayClientChange(
    string Tag,
    IReadOnlyList<string> RemovedEmails,
    IReadOnlyList<JsonObject> AddedClients);

public sealed record XrayClientDiffResult(
    bool IsClientOnlyChange,
    IReadOnlyList<XrayClientChange> Changes,
    bool UpdateRoutes = false);

public static class XrayClientDiff
{
    public static XrayClientDiffResult Compare(string current, string next)
    {
        try
        {
            var oldRoot = JsonNode.Parse(current)?.AsObject() ?? throw new JsonException();
            var newRoot = JsonNode.Parse(next)?.AsObject() ?? throw new JsonException();
            var oldInbounds = ReadInbounds(oldRoot);
            var newInbounds = ReadInbounds(newRoot);
            var changes = CompareInbounds(oldInbounds, newInbounds);
            RemoveClients(oldRoot);
            RemoveClients(newRoot);
            if (JsonNode.DeepEquals(oldRoot, newRoot))
                return new XrayClientDiffResult(true, changes);

            // A sticky pool embeds each member's email in several rules. Only ignore
            // membership of the identities being changed, never targets or rule order.
            if (changes.Count > 0 && oldRoot["api"]?["services"] is JsonArray services &&
                services.Any(s => (string?)s == "RoutingService"))
            {
                var emails = changes.SelectMany(c => c.RemovedEmails.Concat(
                    c.AddedClients.Select(u => u["email"]!.GetValue<string>()))).ToHashSet(StringComparer.Ordinal);
                StripMembership(oldRoot, emails);
                StripMembership(newRoot, emails);
                if (JsonNode.DeepEquals(oldRoot, newRoot))
                    return new XrayClientDiffResult(true, changes, UpdateRoutes: true);
            }
            return new XrayClientDiffResult(false, changes);
        }
        catch (JsonException)
        {
            return new XrayClientDiffResult(false, []);
        }
    }

    private static void StripMembership(JsonObject root, HashSet<string> changed)
    {
        if (root["routing"]?["rules"] is not JsonArray rules) return;
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            if (rules[i]?["user"] is not JsonArray users || users.Count == 0) continue;
            for (var j = users.Count - 1; j >= 0; j--)
                if (users[j] is JsonValue user && changed.Contains(user.GetValue<string>()))
                    users.RemoveAt(j);
            if (users.Count == 0) rules.RemoveAt(i);
        }
    }

    private static IReadOnlyList<XrayClientChange> CompareInbounds(
        IReadOnlyDictionary<string, JsonObject> oldInbounds,
        IReadOnlyDictionary<string, JsonObject> newInbounds)
    {
        var result = new List<XrayClientChange>();
        foreach (var tag in oldInbounds.Keys.Union(newInbounds.Keys, StringComparer.Ordinal))
        {
            if (!oldInbounds.TryGetValue(tag, out var oldInbound) ||
                !newInbounds.TryGetValue(tag, out var newInbound))
            {
                return [];
            }

            var oldClients = ReadClients(oldInbound);
            var newClients = ReadClients(newInbound);
            // An ID rotation reuses the email. Revoke the old client before adding it back.
            var removed = oldClients.Keys.Where(email => !newClients.TryGetValue(email, out var item) ||
                !JsonNode.DeepEquals(oldClients[email], item)).ToArray();
            var added = newClients.Keys.Where(email => !oldClients.TryGetValue(email, out var item) ||
                    !JsonNode.DeepEquals(newClients[email], item))
                .Select(email => newClients[email])
                .ToArray();
            if (removed.Length > 0 || added.Length > 0)
            {
                result.Add(new XrayClientChange(tag, removed, added));
            }
        }

        return result;
    }

    private static Dictionary<string, JsonObject> ReadInbounds(JsonObject root)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (root["inbounds"] is not JsonArray inbounds)
        {
            return result;
        }

        foreach (var item in inbounds)
        {
            if (item is not JsonObject inbound || inbound["tag"]?.GetValue<string>() is not { } tag)
            {
                continue;
            }

            result[tag] = inbound;
        }

        return result;
    }

    private static Dictionary<string, JsonObject> ReadClients(JsonObject inbound)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (inbound["settings"]?["clients"] is not JsonArray clients)
        {
            return result;
        }

        foreach (var item in clients)
        {
            if (item is not JsonObject client || client["email"]?.GetValue<string>() is not { } email)
            {
                continue;
            }

            result[email] = client;
        }

        return result;
    }

    private static void RemoveClients(JsonObject root)
    {
        if (root["inbounds"] is not JsonArray inbounds)
        {
            return;
        }

        foreach (var item in inbounds)
        {
            if (item is JsonObject inbound && inbound["settings"] is JsonObject settings)
            {
                settings.Remove("clients");
            }
        }
    }
}
