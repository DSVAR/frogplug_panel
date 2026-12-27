using FrogPlug.Core;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FrogPlug.Agent.Services;

public sealed class XrayManager
{
    private readonly AgentOptions _options;
    private readonly ICommandRunner _runner;
    private readonly IFileSystem _files;
    private readonly IServiceController _services;
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private string PendingPath => _options.XrayConfigPath + ".pending-users";
    private sealed record PendingChange(bool Routes, Dictionary<string, string[]> Emails);

    public XrayManager(IOptions<AgentOptions> options, ICommandRunner runner, IFileSystem files)
        : this(options, runner, files, new SystemdServiceController(runner))
    {
    }

    public XrayManager(
        IOptions<AgentOptions> options,
        ICommandRunner runner,
        IFileSystem files,
        IServiceController services)
    {
        _options = options.Value;
        _runner = runner;
        _files = files;
        _services = services;
    }

    // Добавление и удаление пользователей без перезапуска.
    public async Task<(bool Success, string Error)> ApplyAsync(string config, CancellationToken cancellationToken)
    {
        await _applyLock.WaitAsync(cancellationToken);
        try { return await ApplyLockedAsync(config, cancellationToken); }
        finally { _applyLock.Release(); }
    }

    private async Task<(bool Success, string Error)> ApplyLockedAsync(string config, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_options.XrayConfigPath) ?? ".";
        _files.CreateDirectory(directory);
        if (!_files.FileExists(PendingPath) &&
            await FileContent.EqualsNormalizedAsync(_files, _options.XrayConfigPath, config, cancellationToken))
        {
            return (true, string.Empty);
        }

        if (await TryApplyClientDiffAsync(config, cancellationToken) is { } update)
        {
            return update;
        }

        // Xray определяет формат по расширению, поэтому временный файл должен оканчиваться на .json.
        var temporary = TemporaryConfigPath(_options.XrayConfigPath);
        var backup = _options.XrayConfigPath + ".bak";
        await _files.WriteTextAsync(temporary, config, cancellationToken);
        var validation = await _runner.RunAsync(_options.XrayBinary,
            ["run", "-test", "-c", temporary], TimeSpan.FromSeconds(20), cancellationToken);
        if (validation.ExitCode != 0)
        {
            _files.DeleteFile(temporary);
            return (false, LimitError(validation.StandardOutput + validation.StandardError));
        }
        if (_files.FileExists(_options.XrayConfigPath))
        {
            _files.CopyFile(_options.XrayConfigPath, backup, true);
        }
        _files.MoveFile(temporary, _options.XrayConfigPath, true);
        var restart = await RestartAsync(cancellationToken);
        if (restart.ExitCode == 0)
        {
            _files.DeleteFile(PendingPath);
            return (true, string.Empty);
        }
        if (_files.FileExists(backup))
        {
            _files.CopyFile(backup, _options.XrayConfigPath, true);
            await RestartAsync(cancellationToken);
        }
        return (false, LimitError(restart.StandardOutput + restart.StandardError));
    }

    private async Task<(bool Success, string Error)?> TryApplyClientDiffAsync(string config, CancellationToken cancellationToken)
    {
        if (!_files.FileExists(_options.XrayConfigPath))
        {
            return null;
        }

        var current = await _files.ReadTextAsync(_options.XrayConfigPath, cancellationToken);
        var diff = XrayClientDiff.Compare(current, config);
        var retry = _files.FileExists(PendingPath);
        if (!diff.IsClientOnlyChange || (!retry && diff.Changes.Count == 0))
        {
            return null;
        }

        // API operations are not transactional. Persist only the affected email
        // labels before the first call, so a failed batch can be reconciled even
        // when the panel reverts to the last on-disk configuration.
        var pending = retry
            ? JsonSerializer.Deserialize<PendingChange>(await _files.ReadTextAsync(PendingPath, cancellationToken))
                ?? throw new InvalidDataException("Invalid pending Xray update")
            : new PendingChange(false, new());
        pending = pending with { Routes = pending.Routes || diff.UpdateRoutes };
        foreach (var change in diff.Changes)
        {
            pending.Emails[change.Tag] = (pending.Emails.GetValueOrDefault(change.Tag) ?? [])
                .Concat(change.RemovedEmails).Concat(change.AddedClients.Select(c => c["email"]!.GetValue<string>()))
                .Distinct(StringComparer.Ordinal).ToArray();
        }
        var additionsPath = _options.XrayConfigPath + ".users.json";
        try
        {
            var changes = diff.Changes;
            if (retry)
            {
                var reconciled = await ReconcileAsync(pending, config, cancellationToken);
                if (reconciled == null) return (false, "Не удалось сверить пользователей Xray");
                changes = reconciled;
            }
            await _files.WriteTextAsync(additionsPath, JsonSerializer.Serialize(pending), cancellationToken);
            _files.MoveFile(additionsPath, PendingPath, true);
            foreach (var change in changes.Where(item => item.RemovedEmails.Count > 0))
            {
                var arguments = new List<string>
                {
                    "api",
                    "rmu",
                    "--server=127.0.0.1:10085",
                    $"-tag={change.Tag}"
                };
                arguments.AddRange(change.RemovedEmails);
                var result = await _runner.RunAsync(
                    _options.XrayBinary,
                    arguments,
                    TimeSpan.FromSeconds(20),
                    cancellationToken);
                if (result.ExitCode != 0 || ReportedCount(result.StandardOutput, "Removed") != change.RemovedEmails.Count)
                {
                    return (false, "Xray не подтвердил удаление пользователей");
                }
            }

            if (pending.Routes)
            {
                using var doc = JsonDocument.Parse(config);
                var routes = JsonSerializer.Serialize(new { routing = doc.RootElement.GetProperty("routing") });
                await _files.WriteTextAsync(additionsPath, routes, cancellationToken);
                var result = await _runner.RunAsync(_options.XrayBinary,
                    ["api", "adrules", "--server=127.0.0.1:10085", "-timeout", "60", additionsPath],
                    TimeSpan.FromSeconds(65), cancellationToken);
                if (result.ExitCode != 0 || result.StandardOutput.Trim() != "{}")
                    return (false, "Xray не подтвердил обновление маршрутов");
            }

            foreach (var change in changes.Where(item => item.AddedClients.Count > 0))
            {
                var additions = BuildAdditionsConfig(change, config);
                await _files.WriteTextAsync(additionsPath, additions, cancellationToken);
                var result = await _runner.RunAsync(
                    _options.XrayBinary,
                    ["api", "adu", "--server=127.0.0.1:10085", additionsPath],
                    TimeSpan.FromSeconds(20),
                    cancellationToken);
                // xray api adu возвращает 0 и при ошибке добавления.
                if (result.ExitCode != 0 || ReportedCount(result.StandardOutput, "Added") != change.AddedClients.Count)
                {
                    return (false, "Xray не подтвердил добавление пользователей");
                }
            }

            // Publish one complete snapshot to the parallel listener.
            await _files.WriteTextAsync(additionsPath, config, cancellationToken);
            _files.MoveFile(additionsPath, _options.XrayConfigPath, true);
            _files.DeleteFile(PendingPath);
            return (true, string.Empty);
        }
        finally
        {
            _files.DeleteFile(additionsPath);
        }
    }

    private async Task<IReadOnlyList<XrayClientChange>?> ReconcileAsync(
        PendingChange pending, string config, CancellationToken token)
    {
        var inbounds = JsonNode.Parse(config)!["inbounds"]!.AsArray();
        var result = new List<XrayClientChange>();
        foreach (var (tag, emails) in pending.Emails)
        {
            var state = await _runner.RunAsync(_options.XrayBinary,
                ["api", "inbounduser", "--server=127.0.0.1:10085", $"-tag={tag}"],
                TimeSpan.FromSeconds(20), token);
            if (state.ExitCode != 0) return null;
            using var doc = JsonDocument.Parse(state.StandardOutput);
            var active = doc.RootElement.TryGetProperty("users", out var users)
                ? users.EnumerateArray().Select(u => u.GetProperty("email").GetString()).ToHashSet()
                : [];
            var desired = inbounds.Single(i => (string?)i?["tag"] == tag)!["settings"]!["clients"]!.AsArray();
            result.Add(new XrayClientChange(tag, emails.Where(e => active.Contains(e)).ToArray(),
                desired.OfType<JsonObject>().Where(u => emails.Contains((string?)u["email"])).ToArray()));
        }
        return result;
    }

    // adu собирает вход заново, поэтому нужны listen, port и protocol (иначе «Added 0 user(s)» при коде 0).
    public static string BuildAdditionsConfig(FrogPlug.Core.XrayClientChange change, string fullConfig)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(fullConfig)!;
        var inbound = root["inbounds"]!.AsArray()
            .First(item => (string?)item!["tag"] == change.Tag)!;
        var clients = new System.Text.Json.Nodes.JsonArray(
            change.AddedClients.Select(client => (System.Text.Json.Nodes.JsonNode)client.DeepClone()).ToArray());
        var addition = new System.Text.Json.Nodes.JsonObject
        {
            ["tag"] = change.Tag,
            ["listen"] = inbound["listen"]?.DeepClone(),
            ["port"] = inbound["port"]?.DeepClone(),
            ["protocol"] = inbound["protocol"]?.DeepClone(),
            ["settings"] = new System.Text.Json.Nodes.JsonObject
            {
                ["clients"] = clients,
                ["decryption"] = "none"
            }
        };
        var document = new System.Text.Json.Nodes.JsonObject
        {
            ["inbounds"] = new System.Text.Json.Nodes.JsonArray(addition)
        };
        return document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    // Строка вида «Added 1 user(s) in total.» / «Removed 1 user(s) in total.».
    public static int ReportedCount(string output, string verb)
    {
        var match = System.Text.RegularExpressions.Regex.Match(output ?? string.Empty, verb + @"\s+(\d+)\s+user");
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
    }

    public Task<CommandResult> RestartAsync(CancellationToken cancellationToken)
    {
        return _services.RestartAsync("xray", cancellationToken);
    }

    public async Task<TrafficStats> GetStatsAsync(bool reset, CancellationToken cancellationToken)
    {
        HysteriaUsage? hysteria = null;
        if (_files.FileExists(_options.HysteriaUsagePath))
        {
            try
            {
                var usage = await _files.ReadTextAsync(_options.HysteriaUsagePath, cancellationToken);
                hysteria = JsonSerializer.Deserialize<HysteriaUsage>(usage);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // This optional cumulative source can be read again on the next poll.
                Console.Error.WriteLine("Unable to read Hysteria cascade traffic snapshot");
            }
        }
        var arguments = new List<string> { "api", "statsquery", "--server=127.0.0.1:10085", "-pattern", "user>>>" };
        if (reset)
        {
            arguments.Add("-reset");
        }
        var result = await _runner.RunAsync(_options.XrayBinary, arguments, TimeSpan.FromSeconds(20), cancellationToken);
        var stats = result.ExitCode == 0 ? AgentParsers.ParseStats(result.StandardOutput) : new TrafficStats(new());
        return stats with { Hysteria = hysteria };
    }

    private static string LimitError(string error) => error.Length <= 4096 ? error : error[..4096];

    public static string TemporaryConfigPath(string configPath)
    {
        var directory = Path.GetDirectoryName(configPath) ?? string.Empty;
        return Path.Combine(directory, Path.GetFileNameWithoutExtension(configPath) + ".new.json");
    }
}
