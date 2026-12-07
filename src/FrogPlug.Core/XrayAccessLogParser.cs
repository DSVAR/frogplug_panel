using System.Net;
using System.Text.RegularExpressions;

namespace FrogPlug.Core;

public sealed record CaughtDomainEntry(
    string Domain,
    string LastRoute,
    int Count,
    string LastSeen);

public static partial class XrayAccessLogParser
{
    [GeneratedRegex(@"^(?<ts>\d{4}/\d{2}/\d{2}\s+\d{2}:\d{2}:\d{2})(?:\.\d+)?\s+from\s+\S+\s+accepted\s+(?:tcp|udp):(?<host>[^:\s]+):\d+\s+\[(?<in>[^\]]+?)\s*->\s*(?<out>[^\]]+)\]", RegexOptions.Compiled)]
    private static partial Regex AccessLineRegex();

    public static IReadOnlyList<CaughtDomainEntry> ParseDomains(string? logText)
    {
        if (string.IsNullOrWhiteSpace(logText))
        {
            return [];
        }

        var map = new Dictionary<string, (string LastRoute, int Count, string LastSeen)>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in logText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = AccessLineRegex().Match(rawLine);
            if (!match.Success)
            {
                continue;
            }

            var inbound = match.Groups["in"].Value.Trim();
            var outbound = match.Groups["out"].Value.Trim();
            if (string.Equals(inbound, "api", StringComparison.OrdinalIgnoreCase)
                || string.Equals(outbound, "api", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var host = match.Groups["host"].Value.Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(host)
                || host.StartsWith('[')
                || IPAddress.TryParse(host, out _)
                || Uri.CheckHostName(host) != UriHostNameType.Dns)
            {
                continue;
            }

            var ts = match.Groups["ts"].Value;
            if (map.TryGetValue(host, out var existing))
            {
                map[host] = (outbound, existing.Count + 1, ts);
            }
            else
            {
                map[host] = (outbound, 1, ts);
            }
        }

        return map
            .Select(pair => new CaughtDomainEntry(pair.Key, pair.Value.LastRoute, pair.Value.Count, pair.Value.LastSeen))
            .OrderByDescending(item => item.LastSeen, StringComparer.Ordinal)
            .ThenByDescending(item => item.Count)
            .ThenBy(item => item.Domain, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static readonly string[] PopularSuffixes =
    [
        // Social & Video & Messengers
        "instagram.com",
        "cdninstagram.com",
        "fbcdn.net",
        "facebook.com",
        "whatsapp.com",
        "whatsapp.net",
        "youtube.com",
        "youtu.be",
        "googlevideo.com",
        "ytimg.com",
        "ggpht.com",
        "tiktok.com",
        "tiktokcdn.com",
        "musical.ly",
        "telegram.org",
        "t.me",
        "discord.com",
        "discordapp.com",
        "discord.gg",
        "discord.media",
        "reddit.com",
        "redd.it",
        "redditspace.com",
        "twitch.tv",
        "ttvnw.net",
        "x.com",
        "twitter.com",
        "twimg.com",
        "spotify.com",
        "scdn.co",
        "netflix.com",
        "nflxvideo.net",
        // AI & Dev & Gaming
        "chatgpt.com",
        "openai.com",
        "github.com",
        "githubusercontent.com",
        "steampowered.com",
        "steamcommunity.com",
        "steamstatic.com",
        // Google / Apple / Microsoft / Device background & NTP
        "googleapis.com",
        "gstatic.com",
        "google.com",
        "google.fastly-edge.com",
        "recaptcha.net",
        "doubleclick.net",
        "googletagmanager.com",
        "google-analytics.com",
        "app-measurement.com",
        "crashlytics.com",
        "apple.com",
        "icloud.com",
        "mzstatic.com",
        "microsoft.com",
        "live.com",
        "pool.ntp.org",
        "cloudflare.com",
        "vivoglobal.com",
        "nothingtech.link",
        "baidu.com",
        // Mobile Ads / Analytics SDKs
        "unity3d.com",
        "appsflyersdk.com",
        "rayjump.com",
        "vungle.com",
        "mixpanel.com",
        "amplitude.com",
        "adjust.com",
        "branch.io",
        "onesignal.com",
        "applovin.com",
        "ironsrc.com",
        "mopub.com",
        "sentry.io"
    ];

    public static bool IsPopularNoise(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalized = host.Trim().TrimEnd('.');
        return PopularSuffixes.Any(suffix =>
            string.Equals(normalized, suffix, StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase));
    }
}
