using FrogPlug.Server.Data;

namespace FrogPlug.Server.Services;

public static class RoutingRuleList
{
    public static readonly string[] Categories = ["Основные правила", "Спам", "Реклама и трекеры", "RU-сервисы", "Зарубежные сервисы", "Прочее"];

    public static string Category(RoutingRule rule)
    {
        var comment = rule.Comment ?? "";
        var caught = comment.StartsWith("Catcher ", StringComparison.OrdinalIgnoreCase)
            || comment.StartsWith("Из ловца", StringComparison.OrdinalIgnoreCase);
        if (rule.Target == "block" && (comment.Contains("спам", StringComparison.OrdinalIgnoreCase)
            || comment.Contains("spam", StringComparison.OrdinalIgnoreCase))) return "Спам";
        if (!caught) return "Основные правила";
        return rule.Target switch
        {
            // Bulk catcher blocks were verified against category-ads-all.
            "block" when comment.StartsWith("Catcher 2026-12-14:", StringComparison.Ordinal) => "Реклама и трекеры",
            "role:RuExit" => "RU-сервисы",
            "role:Exit" or "role:GoogleExit" => "Зарубежные сервисы",
            _ => "Прочее"
        };
    }

    public static List<RoutingRule> Filter(IEnumerable<RoutingRule> rules, string category, string? search)
    {
        var query = search?.Trim() ?? "";
        return rules.Where(r => Category(r) == category && (query.Length == 0
            || r.Value.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (r.Comment?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || r.Target.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(r => r.Order).ThenBy(r => r.Id).ToList();
    }

    public static int PageCount(int count, int size) => Math.Max(1, (count + size - 1) / size);
    public static int ClampPage(int page, int count, int size) => Math.Clamp(page, 1, PageCount(count, size));
}
