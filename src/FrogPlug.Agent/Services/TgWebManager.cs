using System.Text.Json;
using FrogPlug.Core;
using Microsoft.Extensions.Options;

namespace FrogPlug.Agent.Services;

public sealed record TgWebResult(bool Success, string? Error = null);

// Подмена на настоящий сайт для Telegram Web.
public sealed class TgWebManager(
    IFileSystem files,
    ICommandRunner runner,
    IServiceController services,
    IOptions<AgentOptions> options)
{
    private const string DirectoryPath = "/etc/tproxy-server";
    private const string ConfigPath = DirectoryPath + "/config.json";
    private const string ProfilesPath = DirectoryPath + "/profiles.json";
    private const string UnitPath = "/etc/systemd/system/tgweb.service";
    private const string MtProxyDirectoryPath = "/etc/mtproxy";
    private const string MtProxyStartPath = MtProxyDirectoryPath + "/start.sh";
    private const string MtProxySecretPath = MtProxyDirectoryPath + "/proxy-secret";
    private const string MtProxyConfigPath = MtProxyDirectoryPath + "/proxy-multi.conf";
    private const string MtProxyUnitPath = "/etc/systemd/system/mtproxy.service";
    private const string MtProxySecretBase64 =
        "xPn6ypZ45rtIrWx+LOXA0kQwZF1VSt3rVUGeA02mJyHQRuqrblKrFKlaRD7Ps0Y+" +
        "eaBaZmEq35yu2ovpqA2mmG+wpv84evhNiO86ZBNxPlwzd/bho9R9mfXgxW7s6PBc" +
        "VMSQsHnjG++C/w7o8rCjJ1bSScXyEmmBbLcGGyZdshI=";
    private const string MtProxyConfigText = """
# force_probability 10 10
default 2;
proxy_for 1 149.154.175.50:8888;
proxy_for -1 149.154.175.50:8888;
proxy_for 2 149.154.161.144:8888;
proxy_for -2 149.154.161.184:8888;
proxy_for 203 91.105.192.110:443;
proxy_for -203 91.105.192.110:443;
proxy_for 3 149.154.175.100:8888;
proxy_for -3 149.154.175.100:8888;
proxy_for 4 91.108.4.182:8888;
proxy_for 4 91.108.4.222:8888;
proxy_for 4 91.108.4.152:8888;
proxy_for 4 91.108.4.208:8888;
proxy_for 4 91.108.4.132:8888;
proxy_for 4 91.108.4.191:8888;
proxy_for 4 91.108.4.200:8888;
proxy_for 4 91.108.4.165:8888;
proxy_for 4 91.108.4.169:8888;
proxy_for 4 91.108.4.149:8888;
proxy_for -4 149.154.166.120:8888;
proxy_for -4 149.154.165.109:8888;
proxy_for 5 91.108.56.177:8888;
proxy_for 5 91.108.56.176:8888;
proxy_for -5 91.108.56.177:8888;
proxy_for -5 91.108.56.176:8888;
""" + "\n";

    public async Task<TgWebResult> ApplyAsync(TgWebApplyRequest request, CancellationToken cancellationToken)
    {
        if (!request.Enabled || request.Users is {Length:0})
        {
            TelegramFiles.RevokeAll("web");
            await services.StopAsync("tgweb", cancellationToken);
            await services.StopAsync("mtproxy", cancellationToken);
            return new TgWebResult(true);
        }

        try
        {
            var personal = request.Users != null;
            if(!personal && Directory.Exists(TelegramFiles.Root+"/web"))
                return new TgWebResult(false,"Список пользователей WEB обязателен");
            if(personal && IsDockerMode())
                return new TgWebResult(false,"Для личных Telegram-прокси требуется обновлённая systemd-нода");
            var accounts=request.Users ?? [new TelegramAccount("default",request.Secret,0)];
            var updated=personal && await TelegramFiles.Prepare("web",accounts,cancellationToken);
            var config = JsonSerializer.Serialize(new
            {
                public_hostname = request.Hostname,
                listen = "127.0.0.1:8080",
                admin_listen = "127.0.0.1:8081",
                public_dir = "/var/lib/frogplug/site",
                profiles_file = ProfilesPath,
                limits = new { max_profiles = 128 }
            }) + "\n";
            var profiles = JsonSerializer.Serialize(new
            {
                profiles = accounts.Select(account => new
                    {
                        name = account.Name,
                        secret = TgWebLinks.NormalizeSecret(account.Secret),
                        backend = $"127.0.0.1:{request.BackendPort}",
                        // Separate HTTP/2 polls keep large media transfers off the control stream.
                        carrier_mode = personal ? "https-lanes" : "https"
                    })
            }) + "\n";
            var mtProxyScript = MtProxyConfigBuilder.BuildStartScript(
                request.Secret,
                IsDockerMode() ? "frogplug" : "xray");
            var unit=BuildUnit();
            if(personal)
            {
                unit=unit.Replace("[Service]","[Service]\nEnvironment=FP_TELEGRAM=/etc/fp-telegram/web\nUMask=0077")
                    .Replace("[Unit]","[Unit]\nConditionPathExists=/etc/fp-telegram/web/users.json")
                    .Replace("/usr/local/bin/tproxy-server","/usr/local/bin/fp-tgweb");
                mtProxyScript=mtProxyScript.Replace("/usr/local/bin/mtproto-proxy","/usr/local/bin/fp-mtproxy")
                    .Replace("-S "+TgWebLinks.NormalizeSecret(request.Secret),"-S @accounts");
                updated |= !await FileContent.EqualsNormalizedAsync(files,UnitPath,unit,cancellationToken);
            }
            files.CreateDirectory(DirectoryPath);
            files.CreateDirectory(MtProxyDirectoryPath);
            var bootstrapMissing = !files.FileExists(MtProxySecretPath) || !files.FileExists(MtProxyConfigPath);
            var changed = updated || !await FileContent.EqualsNormalizedAsync(files, ConfigPath, config, cancellationToken) ||
                !await FileContent.EqualsNormalizedAsync(files, ProfilesPath, profiles, cancellationToken) ||
                !await FileContent.EqualsNormalizedAsync(files, MtProxyStartPath, mtProxyScript, cancellationToken) ||
                bootstrapMissing;
            if (changed)
            {
                await files.WriteTextAsync(ConfigPath, config, cancellationToken);
                await files.WriteTextAsync(ProfilesPath, profiles, cancellationToken);
                await files.WriteTextAsync(MtProxyStartPath, mtProxyScript, cancellationToken);
                if (bootstrapMissing)
                {
                    files.WriteAllBytes(MtProxySecretPath, Convert.FromBase64String(MtProxySecretBase64));
                    files.WriteAllBytes(MtProxyConfigPath, System.Text.Encoding.UTF8.GetBytes(MtProxyConfigText));
                }
                await runner.RunAsync(
                    "chmod",
                    ["600", ConfigPath, ProfilesPath],
                    TimeSpan.FromSeconds(10),
                    cancellationToken);
                await runner.RunAsync(
                    "chmod",
                    ["700", MtProxyStartPath],
                    TimeSpan.FromSeconds(10),
                    cancellationToken);
                if (!IsDockerMode())
                {
                    await files.WriteTextAsync(UnitPath, unit, cancellationToken);
                    await files.WriteTextAsync(MtProxyUnitPath, personal ? BuildMtProxyUnit()
                        .Replace("[Unit]","[Unit]\nConditionPathExists=/etc/fp-telegram/web/backend.keys") : BuildMtProxyUnit(), cancellationToken);
                    await services.ReloadManagerAsync(cancellationToken);
                }
            }

            var result = await EnsureStartedAsync("mtproxy", changed, cancellationToken);
            if (result.ExitCode == 0)
            {
                result = await EnsureStartedAsync("tgweb", changed, cancellationToken);
            }
            return result.ExitCode == 0
                ? new TgWebResult(true)
                : new TgWebResult(false, "Не удалось запустить tgweb");
        }
        catch (Exception exception)
        {
            return new TgWebResult(false, exception.Message);
        }
    }

    private bool IsDockerMode()
    {
        return options.Value.ServiceMode.Equals("docker", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<CommandResult> EnsureStartedAsync(
        string service,
        bool changed,
        CancellationToken cancellationToken)
    {
        var result = changed
            ? await services.RestartAsync(service, cancellationToken)
            : await services.IsActiveAsync(service, cancellationToken);
        return !changed && result.ExitCode != 0
            ? await services.StartAsync(service, cancellationToken)
            : result;
    }

    private static string BuildUnit()
    {
        return "[Unit]\nDescription=Telegram WEB proxy relay\nAfter=network-online.target\n\n" +
            "[Service]\nType=simple\nExecStart=/usr/local/bin/tproxy-server -config /etc/tproxy-server/config.json " +
            "-profiles-file /etc/tproxy-server/profiles.json\nRestart=always\nRestartSec=5\n\n" +
            "[Install]\nWantedBy=multi-user.target\n";
    }

    private static string BuildMtProxyUnit()
    {
        return "[Unit]\nDescription=Official Telegram MTProxy for Telegram WEB relay\n" +
            "After=network-online.target\n\n[Service]\nType=simple\n" +
            "ExecStart=/etc/mtproxy/start.sh\nRestart=always\nRestartSec=5\n\n" +
            "[Install]\nWantedBy=multi-user.target\n";
    }
}
