using System.Reflection;
using FrogPlug.Core;
using FrogPlug.Server.Components.Pages;
using FrogPlug.Server.Components.Shared;
using FrogPlug.Server.Data;
using FrogPlug.Server.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrogPlug.Tests;

public sealed class RoutingPageRenderTests
{
    [Fact]
    public async Task Bulk_rows_are_not_rendered_until_open_and_only_one_page_is_rendered()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        fixture.Db.RoutingRules.AddRange(Enumerable.Range(1, 2001).Select(i => new RoutingRule
        {
            Id = i, Order = i, MatchType = RoutingMatchType.Full, Value = $"host{i:D4}.example",
            Target = "role:Exit", Comment = "Catcher 2026-12-14: exact host"
        }));
        await fixture.Db.SaveChangesAsync();
        var services = new ServiceCollection().AddLogging()
            .AddSingleton(fixture.Routing).AddSingleton(fixture.Nodes)
            .AddSingleton<IAgentClient>(new FakeAgentClient())
            .AddSingleton<AgentTunnelRegistry>().AddSingleton<ToastService>()
            .AddSingleton<NavigationManager>(new TestNavigation());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new StaticHtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var component = new Routing();
            foreach (var property in typeof(Routing).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(p => p.GetCustomAttribute<InjectAttribute>() is not null))
                property.SetValue(component, provider.GetRequiredService(property.PropertyType));
            var root = renderer.BeginRenderingComponent(component, ParameterView.Empty);
            await root.QuiescenceTask;
            Assert.DoesNotContain("host0001.example", root.ToHtmlString());
            Invoke(component, "ToggleRuleGroup", "Зарубежные сервисы");
            Refresh(component);
            var first = root.ToHtmlString();
            Assert.Contains("host0001.example", first);
            Assert.Contains("host0025.example", first);
            Assert.DoesNotContain("host0026.example", first);
            Invoke(component, "SetRulePage", "Зарубежные сервисы", 2);
            Refresh(component);
            Assert.Contains("host0026.example", root.ToHtmlString());
            Assert.DoesNotContain("host0001.example", root.ToHtmlString());
            typeof(Routing).GetField("RuleSearch", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(component, "host2001");
            Invoke(component, "ResetRulePages");
            Refresh(component);
            Assert.Contains("host2001.example", root.ToHtmlString());
            Assert.DoesNotContain("host0026.example", root.ToHtmlString());
        });
    }

    private static void Invoke(object instance, string method, params object[] args) =>
        typeof(Routing).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(instance, args);
    private static void Refresh(object instance) =>
        typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(instance, null);
    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/routing");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
