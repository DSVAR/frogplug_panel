using System.Text.Json;
using FrogPlug.Core;

namespace FrogPlug.Agent.Services;

internal static class TelegramFiles
{
    internal const string Root = "/etc/fp-telegram";
    internal static void RevokeAll(string protocol)
    {
        var path = Root + "/" + protocol;
        if (!Directory.Exists(path)) return;
        File.Delete(path + "/users.json");
        if (protocol=="web") File.Delete(path + "/backend.keys");
    }
    internal static async Task<bool> Prepare(string protocol, TelegramAccount[] users, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new NotSupportedException();
        var path = Root + "/" + protocol;
        if (!File.Exists("/usr/local/bin/" + (protocol=="mt"?"fp-mtg":"fp-tgweb")) ||
            protocol=="web" && !File.Exists("/usr/local/bin/fp-mtproxy"))
            throw new InvalidOperationException("Не установлены компоненты личных прокси Telegram");
        if (users.Length>128 || users.Select(x=>x.Name).Distinct().Count()!=users.Length ||
            users.Select(x=>TgWebLinks.NormalizeSecret(x.Secret)).Distinct().Count()!=users.Length ||
            users.Any(u=>!System.Text.RegularExpressions.Regex.IsMatch(u.Name,@"^u[1-9][0-9]*\z") || u.Until<0))
            throw new InvalidOperationException("Некорректный список Telegram или превышен лимит 128 профилей");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(Root,mode);
        Directory.CreateDirectory(path,mode);
        async Task<bool> Save(string file,string content)
        {
            var name = Path.Combine(path,file);
            if (File.Exists(name) && await File.ReadAllTextAsync(name,token)==content) return false;
            var tmp = name + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllTextAsync(tmp,content,token);
                File.SetUnixFileMode(tmp,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                File.Move(tmp,name,true);
                return true;
            }
            finally { File.Delete(tmp); }
        }
        var changed = await Save("users.json",JsonSerializer.Serialize(users));
        if (protocol=="web") changed |= await Save("backend.keys",
            string.Concat(users.Select(u=>TgWebLinks.NormalizeSecret(u.Secret)+"\n")));
        return changed;
    }

    internal static async Task<Dictionary<string,TrafficStat>> Read(CancellationToken token)
    {
        var result = new Dictionary<string,TrafficStat>();
        foreach(var protocol in new[]{"mt","web"})
        {
            var path=$"{Root}/{protocol}/totals.json";
            if(!File.Exists(path)) continue;
            try
            {
                var rows=JsonSerializer.Deserialize<Dictionary<string,TrafficStat>>(await File.ReadAllTextAsync(path,token));
                if(rows is null) continue;
                foreach(var (name,value) in rows)
                    if(value is {Up:>=0,Down:>=0}) result[$"{name}-{protocol}"]=value;
            }
            catch(Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return result;
    }
}
