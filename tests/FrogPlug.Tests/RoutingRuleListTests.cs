using FrogPlug.Server.Data;
using FrogPlug.Server.Services;

namespace FrogPlug.Tests;

public sealed class RoutingRuleListTests
{
    private static RoutingRule Rule(int order, string target, string? comment = "Catcher 2026-12-14: exact host; preserve verified Xray route") => new()
    { Id = order, Order = order, MatchType = RoutingMatchType.Full, Value = $"host{order}.example", Target = target, Comment = comment };

    [Theory]
    [InlineData("block", "Реклама и трекеры")]
    [InlineData("role:RuExit", "RU-сервисы")]
    [InlineData("role:Exit", "Зарубежные сервисы")]
    [InlineData("direct", "Прочее")]
    public void Bulk_rules_are_grouped_without_changing_targets(string target, string category)
    {
        var rule = Rule(42, target);
        Assert.Equal(category, RoutingRuleList.Category(rule));
        Assert.Equal(target, rule.Target);
        Assert.Equal(42, rule.Order);
    }

    [Fact]
    public void Spam_requires_explicit_label_and_manual_rules_stay_visible()
    {
        Assert.Equal("Спам", RoutingRuleList.Category(Rule(1, "block", "Спам")));
        Assert.Equal("Основные правила", RoutingRuleList.Category(Rule(2, "block", "Реклама")));
        Assert.Equal("Прочее", RoutingRuleList.Category(Rule(3, "block", "Из ловца адресов")));
        Assert.Equal("Основные правила", RoutingRuleList.Category(Rule(4, "role:RuExit", null)));
    }

    [Fact]
    public void Search_is_case_insensitive_and_retains_global_order()
    {
        var rules = new[] { Rule(20, "role:Exit"), Rule(2, "role:Exit"), Rule(3, "block") };
        var result = RoutingRuleList.Filter(rules, "Зарубежные сервисы", " HOST2 ");
        Assert.Equal(new[] { 2, 20 }, result.Select(r => r.Order));
        Assert.Equal(20, rules[0].Order);
        Assert.Empty(RoutingRuleList.Filter(rules, "Зарубежные сервисы", "missing"));
    }

    [Fact]
    public void Pagination_clamps_after_deletion_and_has_no_gaps()
    {
        var items = Enumerable.Range(1, 2001).Select(i => Rule(i, "role:Exit")).ToArray();
        var sorted = RoutingRuleList.Filter(items, "Зарубежные сервисы", "");
        Assert.Equal(81, RoutingRuleList.PageCount(sorted.Count, 25));
        var ids = Enumerable.Range(1, 81).SelectMany(p => sorted.Skip((p - 1) * 25).Take(25)).Select(r => r.Id);
        Assert.Equal(items.Select(r => r.Id), ids);
        Assert.Equal(1, RoutingRuleList.ClampPage(81, 0, 25));
        Assert.Equal(80, RoutingRuleList.ClampPage(81, 2000, 25));
        Assert.Equal(1, RoutingRuleList.ClampPage(-1, 2000, 25));
    }
}
