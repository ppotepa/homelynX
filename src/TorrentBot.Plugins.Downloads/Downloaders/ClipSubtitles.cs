using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TorrentBot.Plugins.Downloads.Downloaders;

/// <summary>Aligns downloaded source captions with a yt-dlp video section.</summary>
internal static class ClipSubtitles
{
    private static readonly Regex CuePattern = new(
        @"^(?<start>\d{2}:\d{2}:\d{2},\d{3})[ \t]*-->[ \t]*(?<end>\d{2}:\d{2}:\d{2},\d{3})[^\r\n]*\r?\n(?<text>.*?)(?=\r?\n[ \t]*\r?\n|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    public static string Prepare(string directory, string languages, TimeSpan clipStart, TimeSpan clipEnd)
    {
        var files = Directory.EnumerateFiles(directory)
            .Where(path => path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length == 0)
        {
            throw new InvalidOperationException("Nie znaleziono napisów w wybranych językach.");
        }

        var prepared = files
            .Select(path => (Path: path, Content: Rebase(File.ReadAllText(path), clipStart, clipEnd)))
            .Where(item => item.Content.Length > 0)
            .ToArray();
        var selected = SelectTrack(prepared.Select(item => item.Path), languages);
        if (selected is null)
        {
            throw new InvalidOperationException("W wybranym fragmencie nie ma napisów w żądanym języku.");
        }

        foreach (var file in files)
        {
            var content = prepared.FirstOrDefault(item => item.Path == file).Content;
            if (content is null)
            {
                File.Delete(file);
            }
            else
            {
                File.WriteAllText(file, content, new UTF8Encoding(false));
            }
        }

        return selected;
    }

    private static string? SelectTrack(IEnumerable<string> paths, string languages)
    {
        var files = paths.ToArray();
        var requested = languages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (requested.Contains("all", StringComparer.OrdinalIgnoreCase))
        {
            return files.FirstOrDefault(path => TrackLanguage(path).Equals("en", StringComparison.OrdinalIgnoreCase))
                ?? files.FirstOrDefault();
        }

        foreach (var language in requested)
        {
            var exact = files.FirstOrDefault(path => TrackLanguage(path).Equals(language, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            var regional = files.FirstOrDefault(path => TrackLanguage(path).StartsWith(language + "-", StringComparison.OrdinalIgnoreCase));
            if (regional is not null)
            {
                return regional;
            }
        }

        return null;
    }

    private static string TrackLanguage(string path) =>
        Path.GetFileNameWithoutExtension(path).Split('.').Last();

    private static string Rebase(string source, TimeSpan clipStart, TimeSpan clipEnd)
    {
        var cues = new List<Cue>();
        foreach (Match match in CuePattern.Matches(source))
        {
            var start = TimeSpan.ParseExact(match.Groups["start"].Value, @"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);
            var end = TimeSpan.ParseExact(match.Groups["end"].Value, @"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);
            if (end <= clipStart || start >= clipEnd)
            {
                continue;
            }

            var text = match.Groups["text"].Value.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var localStart = start > clipStart ? start - clipStart : TimeSpan.Zero;
            var localEnd = end < clipEnd ? end - clipStart : clipEnd - clipStart;
            if (localEnd <= localStart)
            {
                continue;
            }

            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            cues.Add(new Cue(localStart, localEnd, lines));
        }

        var prepared = IsRollingTrack(cues) ? StabilizeRollingTrack(cues) : cues;
        return prepared.Count == 0 ? string.Empty : string.Join("\n\n", prepared.Select((cue, index) =>
            $"{index + 1}\n{Format(cue.Start)} --> {Format(cue.End)}\n{string.Join('\n', cue.Lines)}")) + "\n";
    }

    private static bool IsRollingTrack(List<Cue> cues)
    {
        var visible = cues.Where(cue => cue.End - cue.Start >= TimeSpan.FromMilliseconds(100)).ToArray();
        var overlaps = 0;
        for (var index = 1; index < visible.Length; index++)
        {
            var previous = visible[index - 1];
            var current = visible[index];
            var gap = current.Start - previous.End;
            if (previous.Lines.Length > 1 && current.Lines.Length > 1 &&
                gap >= TimeSpan.Zero && gap <= TimeSpan.FromMilliseconds(100) &&
                SameLine(previous.Lines[^1], current.Lines[0]))
            {
                overlaps++;
            }
        }

        return overlaps > 0 && overlaps * 2 >= visible.Length - 1;
    }

    private static List<Cue> StabilizeRollingTrack(List<Cue> cues)
    {
        var result = new List<Cue>();
        Cue? previous = null;
        foreach (var cue in cues.Where(cue => cue.End - cue.Start >= TimeSpan.FromMilliseconds(100)))
        {
            var overlap = 0;
            if (previous is not null)
            {
                var largest = Math.Min(previous.Lines.Length, cue.Lines.Length);
                for (var count = largest; count > 0; count--)
                {
                    if (Enumerable.Range(0, count).All(index =>
                        SameLine(previous.Lines[previous.Lines.Length - count + index], cue.Lines[index])))
                    {
                        overlap = count;
                        break;
                    }
                }
            }

            if (overlap < cue.Lines.Length)
            {
                result.Add(cue with { Lines = cue.Lines[overlap..] });
            }

            previous = cue;
        }

        for (var index = 0; index < result.Count - 1; index++)
        {
            var gap = result[index + 1].Start - result[index].End;
            if (gap >= TimeSpan.Zero && gap <= TimeSpan.FromMilliseconds(100))
            {
                result[index] = result[index] with { End = result[index + 1].Start };
            }
        }

        return result;
    }

    private static bool SameLine(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed record Cue(TimeSpan Start, TimeSpan End, string[] Lines);

    private static string Format(TimeSpan value) =>
        $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00},{value.Milliseconds:000}";
}
