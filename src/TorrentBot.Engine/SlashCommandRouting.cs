namespace TorrentBot.Engine;

/// <summary>
/// Shared slash-command → capability routing for Telegram and CLI adapters.
/// </summary>
public static class SlashCommandRouting
{
    public static IReadOnlyDictionary<string, string> CapabilityOverrides { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["/download_search"] = "torrent.search",
            ["/list"] = "system.help",
            ["/commands"] = "system.help",
            ["/disk"] = "maintenance.disk",
            ["/time"] = "tools.time",
            ["/service"] = "tools.services",
            ["/download_media"] = "download.start_media",
            ["/orphans"] = "maintenance.cleanup",
            ["/clear_all"] = "maintenance.cleanup",
            ["/delete_failed"] = "maintenance.cleanup",
            ["/delete_incomplete"] = "maintenance.cleanup",
            ["/clear_cache"] = "maintenance.cleanup",
            ["/duplicates"] = "maintenance.duplicates",
            ["/clear_history"] = "maintenance.clear_history",
        };

    public static string NormalizeCommand(string raw)
    {
        var command = raw.Trim().ToLowerInvariant();
        var at = command.IndexOf('@');
        if (at > 0)
        {
            command = command[..at];
        }

        return command;
    }

    public static string? ResolveCapabilityOverride(string command) =>
        CapabilityOverrides.TryGetValue(NormalizeCommand(command), out var capability)
            ? capability
            : null;

    public static IReadOnlyDictionary<string, object?>? ParseParameters(string command, string? remainder)
    {
        var normalized = NormalizeCommand(command);
        if (string.IsNullOrWhiteSpace(remainder))
        {
            if (normalized.Equals("/orphans", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object?> { ["scope"] = "orphaned" };
            if (normalized.Equals("/clear_all", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object?> { ["scope"] = "all" };
            if (normalized.Equals("/delete_failed", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object?> { ["scope"] = "failed" };
            if (normalized.Equals("/delete_incomplete", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object?> { ["scope"] = "incomplete" };
            if (normalized.Equals("/clear_cache", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object?> { ["scope"] = "cache" };
            if (normalized.Equals("/clear_history", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object?>();
            if (normalized.Equals("/jobs", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object?> { ["text"] = string.Empty };
            return null;
        }

        return normalized switch
        {
            "/search" or "/torrent_search" or "/download_search" =>
                new Dictionary<string, object?> { ["query"] = remainder.Trim() },
            "/select" => new Dictionary<string, object?>
            {
                ["index"] = int.TryParse(remainder.Trim(), out var index) ? index : remainder.Trim()
            },
            "/download_candidate" => new Dictionary<string, object?>
            {
                ["title"] = remainder.Trim(),
                ["query"] = remainder.Trim()
            },
            "/download" => ParseKeyValuePairs(remainder),
            "/download_media" => ParseMediaParameters(remainder),
            "/pause" or "/resume" or "/cancel" => ParseControlParameters(remainder),
            "/jobs" => new Dictionary<string, object?> { ["text"] = remainder.Trim() },
            "/cleanup" or "/cancel_all" or "/clear_history" => ParseMaintenanceParameters(remainder),
            "/orphans" => ParseMaintenanceParameters($"scope=orphaned {remainder}"),
            "/clear_all" => ParseMaintenanceParameters($"scope=all {remainder}"),
            "/delete_failed" => ParseMaintenanceParameters($"scope=failed {remainder}"),
            "/delete_incomplete" => ParseMaintenanceParameters($"scope=incomplete {remainder}"),
            "/clear_cache" => ParseMaintenanceParameters($"scope=cache {remainder}"),
            "/torrent_pause" or "/torrent_resume" or "/torrent_delete" =>
                new Dictionary<string, object?> { ["hash"] = remainder.Trim() },
            "/job_cancel" => new Dictionary<string, object?>
            {
                ["jobId"] = remainder.Trim(),
                ["id"] = remainder.Trim()
            },
            "/find_large_files" => int.TryParse(remainder.Trim(), out var minMb)
                ? new Dictionary<string, object?> { ["min_mb"] = minMb }
                : new Dictionary<string, object?> { ["text"] = remainder.Trim() },
            "/note" or "/todo" or "/remind" or "/reminders" or "/timer" or "/timers"
                or "/poll" or "/choose" or "/dice" or "/paste" or "/calc" or "/convert"
                or "/password" or "/passphrase" or "/hash" or "/uuid" or "/base64" or "/slug"
                or "/date" or "/timestamp" or "/weather" or "/rate" or "/qr" or "/barcode" or "/shorten" or "/url" or "/json" or "/urlencode" or "/color" or "/text_stats" or "/base" or "/mediainfo" or "/thumbnail" or "/extract_audio" or "/gif" or "/compress" or "/chiptune" or "/read" or "/screenshot" or "/track" or "/home" or "/location" or "/distance" or "/map" or "/translate" or "/summarize" or "/rewrite" or "/extract_tasks"
                or "/files" or "/trash" or "/service_logs" or "/network" or "/services" or "/webhook" =>
                new Dictionary<string, object?> { ["text"] = remainder.Trim() },
            _ => new Dictionary<string, object?> { ["text"] = remainder.Trim() }
        };
    }

    private static Dictionary<string, object?> ParseKeyValuePairs(string remainder)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var token in remainder.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = token.IndexOf('=');
            if (idx > 0)
            {
                result[token[..idx]] = token[(idx + 1)..];
            }
            else if (!result.ContainsKey("url") && Uri.TryCreate(token, UriKind.Absolute, out _))
            {
                result["url"] = token;
                result["provider"] = "torrent";
            }
            else if (!result.ContainsKey("query"))
            {
                result["query"] = token;
            }
        }

        if (!result.ContainsKey("provider"))
        {
            result["provider"] = "torrent";
        }

        return result;
    }

    private static Dictionary<string, object?> ParseControlParameters(string remainder)
    {
        if (remainder.StartsWith("job:", StringComparison.OrdinalIgnoreCase))
        {
            return new Dictionary<string, object?> { ["jobId"] = remainder[4..] };
        }

        if (remainder.StartsWith("job-", StringComparison.OrdinalIgnoreCase)
            || remainder.StartsWith("dl-", StringComparison.OrdinalIgnoreCase))
        {
            return new Dictionary<string, object?> { ["jobId"] = remainder.Trim() };
        }

        return new Dictionary<string, object?> { ["id"] = remainder, ["hash"] = remainder };
    }

    private static Dictionary<string, object?> ParseMaintenanceParameters(string remainder)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var token in remainder.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = token.IndexOf('=');
            if (separator > 0)
            {
                result[token[..separator]] = token[(separator + 1)..];
                continue;
            }

            var value = token.Trim().ToLowerInvariant();
            if (value is "preview" or "apply") result["action"] = value;
            else if (value is "temp" or "tmp" or "incomplete" or "downloads" or "failed" or "cache" or "all" or "media" or "torrent" or "torrents" or "orphaned" or "orphans") result["scope"] = value;
            else if (value is "confirm") result["confirm"] = value;
            else if (value.Length > 1 && (value[^1] is 'm' or 'h' or 'd')) result["olderThan"] = value;
        }
        return result;
    }

    private static Dictionary<string, object?> ParseMediaParameters(string remainder)
    {
        var tokens = remainder.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var isStoryboard = tokens.Any(token => token.Equals("storyboard", StringComparison.OrdinalIgnoreCase)
            || token.Equals("snapshots", StringComparison.OrdinalIgnoreCase)
            || token.Equals("contact-sheet", StringComparison.OrdinalIgnoreCase)
            || token.Equals("contactsheet", StringComparison.OrdinalIgnoreCase)
            || token.Equals("format=storyboard", StringComparison.OrdinalIgnoreCase)
            || token.Equals("type=storyboard", StringComparison.OrdinalIgnoreCase));
        if (tokens.Length > 0 && Uri.TryCreate(tokens[0], UriKind.Absolute, out _))
        {
            result["url"] = tokens[0];
            result["provider"] = "media";
        }

        if (isStoryboard)
        {
            result["format"] = "storyboard";
        }

        foreach (var token in tokens.Skip(1))
        {
            var raw = token.Trim();
            var separator = raw.IndexOf('=');
            var key = separator > 0 ? raw[..separator].Trim().ToLowerInvariant() : string.Empty;
            var value = (separator > 0 ? raw[(separator + 1)..] : raw).Trim().ToLowerInvariant();
            if ((key is "format" or "type")
                && (value is "mp3" or "mp4" or "srt" or "subtitles" or "subs" or "storyboard"))
            {
                result["format"] = value is "srt" or "subs" ? "subtitles" : value;
                if (value == "srt")
                {
                    result["subtitles"] = "all,auto";
                }
            }
            else if (isStoryboard && key == "format" && value is "jpg" or "jpeg" or "png" or "webp")
            {
                result["imageFormat"] = value == "jpeg" ? "jpg" : value;
            }
            else if (value is "storyboard" or "snapshots" or "contact-sheet" or "contactsheet")
            {
                result["format"] = "storyboard";
            }
            else if (value is "mp3" or "mp4")
            {
                result["format"] = value;
            }
            else if (key is "quality" or "bitrate" or "height")
            {
                result["quality"] = value.TrimEnd('k', 'p');
            }
            else if (isStoryboard && key == "every")
            {
                result["every"] = value;
            }
            else if (isStoryboard && key == "count" && int.TryParse(value, out var count))
            {
                result["count"] = count;
            }
            else if (isStoryboard && key == "width" && int.TryParse(value, out var width))
            {
                result["width"] = width;
            }
            else if (isStoryboard && key is "cols" or "columns" && int.TryParse(value, out var columns))
            {
                result["columns"] = columns;
            }
            else if (isStoryboard && key == "output" && value is "sheet" or "zip" or "both")
            {
                result["output"] = value;
            }
            else if (isStoryboard && key is "image_quality" or "imagequality" && int.TryParse(value, out var imageQuality))
            {
                result["imageQuality"] = imageQuality;
            }
            else if (isStoryboard && key == "timestamps" && value is "on" or "off" or "true" or "false" or "yes" or "no" or "1" or "0")
            {
                result["timestamps"] = value is "on" or "true" or "yes" or "1";
            }
            else if (isStoryboard && key is "subs" or "subtitles" && value != "off")
            {
                result["subtitles"] = value.Contains("auto", StringComparison.Ordinal)
                    ? value
                    : $"{value},auto";
            }
            else if (isStoryboard && key is "start" or "end" && IsTimestampToken(value))
            {
                result[key == "start" ? "clipStart" : "clipEnd"] = value;
            }
            else if ((value.EndsWith('k') || value.EndsWith('p'))
                && int.TryParse(value[..^1], out _))
            {
                result["quality"] = value[..^1];
            }
            else if (int.TryParse(value, out _))
            {
                result["quality"] = value;
            }
        }

        if (isStoryboard && !result.ContainsKey("clipStart") && !result.ContainsKey("clipEnd"))
        {
            var storyboardAt = Array.FindIndex(tokens, token => token.Equals("storyboard", StringComparison.OrdinalIgnoreCase)
                || token.Equals("snapshots", StringComparison.OrdinalIgnoreCase)
                || token.Equals("contact-sheet", StringComparison.OrdinalIgnoreCase)
                || token.Equals("contactsheet", StringComparison.OrdinalIgnoreCase));
            if (storyboardAt >= 0)
            {
                var range = tokens[(storyboardAt + 1)..]
                    .Where(IsTimestampToken)
                    .Take(2)
                    .ToArray();
                if (range.Length == 2)
                {
                    result["clipStart"] = range[0];
                    result["clipEnd"] = range[1];
                }
            }
        }

        if (TryParseClip(remainder, out var clipStart, out var clipEnd))
        {
            result["clipStart"] = clipStart;
            result["clipEnd"] = clipEnd;
        }

        var subtitlesAt = Array.FindIndex(tokens, token => token.Equals("srt", StringComparison.OrdinalIgnoreCase)
            || token.Equals("subtitles", StringComparison.OrdinalIgnoreCase)
            || token.Equals("subs", StringComparison.OrdinalIgnoreCase));
        if (subtitlesAt >= 0)
        {
            var languages = tokens[(subtitlesAt + 1)..]
                .Where(token => System.Text.RegularExpressions.Regex.IsMatch(token, "^(?:[a-z]{2,3}(?:-[a-z]+)?|all|auto|fast|best)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .Select(token => token.ToLowerInvariant())
                .ToArray();
            var subtitleCommand = tokens[subtitlesAt];
            var includeAutoByDefault = subtitleCommand.Equals("srt", StringComparison.OrdinalIgnoreCase);
            var fast = languages.Contains("fast", StringComparer.Ordinal);
            var best = languages.Contains("best", StringComparer.Ordinal);
            var selectedLanguages = languages.Where(language => language is not "auto" and not "fast" and not "best").ToArray();
            if (selectedLanguages.Length == 0)
            {
                selectedLanguages = ["all"];
            }

            var includeAuto = includeAutoByDefault || languages.Contains("auto", StringComparer.Ordinal);
            var subtitleOptions = includeAuto ? selectedLanguages.Append("auto") : selectedLanguages;
            string[] modelOptions = best ? ["best"] : fast ? ["fast"] : [];
            result["subtitles"] = string.Join(',', subtitleOptions.Concat(modelOptions));
            if (!result.ContainsKey("format"))
            {
                result["format"] = "subtitles";
            }
        }

        // A summary is made from subtitles, so asking for one alone implies "srt".
        if (tokens.Skip(1).Any(IsSummaryToken))
        {
            var current = result.TryGetValue("subtitles", out var existing) ? existing?.ToString() : null;
            result["subtitles"] = string.IsNullOrWhiteSpace(current) ? "all,auto,summary" : $"{current},summary";
            if (!result.ContainsKey("format"))
            {
                result["format"] = "subtitles";
            }
        }

        return result;
    }

    private static bool IsSummaryToken(string token) =>
        token.Equals("summary", StringComparison.OrdinalIgnoreCase)
        || token.Equals("streszczenie", StringComparison.OrdinalIgnoreCase)
        || token.Equals("tldr", StringComparison.OrdinalIgnoreCase);

    private static bool IsTimestampToken(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, @"^\d{1,3}(?::\d{1,2}){0,2}$");

    public static bool TryParseClip(string text, out string start, out string end)
    {
        start = string.Empty;
        end = string.Empty;
        var patterns = new[]
        {
            @"\bclip\s*\(\s*(?<start>\d{1,2}(?::\d{2}){0,2})\s*,\s*(?<end>\d{1,2}(?::\d{2}){0,2})\s*\)",
            @"\bclip\s*=\s*(?<start>\d{1,2}(?::\d{2}){0,2})\s*[,\-]\s*(?<end>\d{1,2}(?::\d{2}){0,2})",
            @"\bclip\s+(?<start>\d{1,2}(?::\d{2}){0,2})\s+(?<end>\d{1,2}(?::\d{2}){0,2})",
            @"(?<start>\d{1,2}(?::\d{2}){0,2})\s*-\s*(?<end>\d{1,2}(?::\d{2}){0,2})"
        };
        var match = patterns
            .Select(pattern => System.Text.RegularExpressions.Regex.Match(text, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .FirstOrDefault(candidate => candidate.Success);
        if (match is null)
        {
            return false;
        }

        start = match.Groups["start"].Value;
        end = match.Groups["end"].Value;
        return true;
    }
}
