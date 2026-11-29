using System.Text.RegularExpressions;

namespace CheapHours.ArchitectureTests;

/// <summary>
/// The rules for the repository's documentation, checked on the Markdown text: every relative link or image, and every
/// <c>src</c>, <c>srcset</c> and <c>href</c> of the HTML the README uses for its diagrams, names a file or directory
/// that exists; and every diagram source in <c>docs/diagrams</c> has its light and dark image in <c>docs/images</c>.
/// Absolute URLs, <c>mailto:</c> and links to an anchor on the same page are not checked, nor is anything inside code.
/// </summary>
internal static partial class DocumentationLinks
{
    public const string DiagramDirectory = "docs/diagrams";
    public const string ImageDirectory = "docs/images";

    /// <summary>
    /// Checks one Markdown file and returns one message per broken link, naming the file, the line and the target.
    /// </summary>
    /// <param name="file">The file's path relative to the repository root, with forward slashes.</param>
    /// <param name="text">The file's text.</param>
    /// <param name="exists">Whether a path relative to the repository root (forward slashes) is a file or directory.</param>
    public static IReadOnlyList<string> Check(string file, string text, Func<string, bool> exists)
    {
        var violations = new List<string>();
        var directory = file.Contains('/', StringComparison.Ordinal) ? file[..file.LastIndexOf('/')] : string.Empty;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inFence = false;

        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (inFence)
            {
                continue;
            }

            foreach (var target in Targets(CodeSpan().Replace(lines[i], string.Empty)))
            {
                var path = PathOf(target);
                if (path is null)
                {
                    continue;
                }

                var resolved = Resolve(directory, path);
                if (resolved is null || !exists(resolved))
                {
                    violations.Add($"{file}:{i + 1}: '{target}' does not exist");
                }
            }
        }

        return violations;
    }

    /// <summary>Returns one message per diagram source whose light or dark image is missing.</summary>
    /// <param name="sources">Diagram sources relative to the repository root, for example <c>docs/diagrams/system.mmd</c>.</param>
    /// <param name="exists">Whether a path relative to the repository root is a file.</param>
    public static IReadOnlyList<string> MissingDiagramImages(IEnumerable<string> sources, Func<string, bool> exists)
    {
        var violations = new List<string>();
        foreach (var source in sources)
        {
            var name = source[(source.LastIndexOf('/') + 1)..];
            name = name.EndsWith(".mmd", StringComparison.Ordinal) ? name[..^4] : name;
            foreach (var variant in new[] { "light", "dark" })
            {
                var image = $"{ImageDirectory}/{name}-{variant}.svg";
                if (!exists(image))
                {
                    violations.Add($"{source}: its image {image} does not exist (run scripts/render-diagrams.sh)");
                }
            }
        }

        return violations;
    }

    private static IEnumerable<string> Targets(string line)
    {
        foreach (Match match in MarkdownLink().Matches(line))
        {
            yield return match.Groups["target"].Value;
        }

        foreach (Match match in HtmlAttribute().Matches(line))
        {
            var value = match.Groups["value"].Value;
            if (match.Groups["name"].Value == "srcset")
            {
                // "a.svg 1x, b.svg 2x": each candidate's URL is its first word.
                foreach (var candidate in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    yield return candidate.Split(' ', 2)[0];
                }
            }
            else
            {
                yield return value;
            }
        }
    }

    /// <summary>The path part of a relative target, or null when the target is not checked.</summary>
    private static string? PathOf(string target)
    {
        if (target.Length == 0
            || target.StartsWith('#')
            || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var end = target.IndexOfAny(['#', '?']);
        var path = Uri.UnescapeDataString(end < 0 ? target : target[..end]);
        return path.Length == 0 ? null : path;
    }

    /// <summary>The target relative to the repository root, or null when it leaves the repository.</summary>
    private static string? Resolve(string directory, string path)
    {
        var segments = new List<string>();
        var start = path.StartsWith('/') ? string.Empty : directory;
        foreach (var segment in $"{start}/{path}".Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return string.Join('/', segments);
    }

    // [text](target) and ![alt](target "title"); the target ends at whitespace or the closing parenthesis.
    [GeneratedRegex(@"\]\((?<target>[^)\s]+)(?:\s+""[^""]*"")?\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"\b(?<name>src|srcset|href)\s*=\s*""(?<value>[^""]*)""")]
    private static partial Regex HtmlAttribute();

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex CodeSpan();
}
