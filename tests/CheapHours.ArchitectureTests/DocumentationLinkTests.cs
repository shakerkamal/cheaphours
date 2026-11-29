namespace CheapHours.ArchitectureTests;

/// <summary>
/// Every relative link in the README, AGENTS.md and docs resolves, and every diagram source has its images. Each rule
/// is proven once by a planted violation.
/// </summary>
public sealed class DocumentationLinkTests
{
    // The git-ignored build plan is local only; a link from it may point anywhere.
    private static readonly string[] Ignored = ["docs/plan.md"];

    private static readonly string[] RootFiles = ["README.md", "AGENTS.md"];

    [Fact]
    public void The_documentation_is_found()
    {
        var files = DocumentationFiles();

        Assert.Contains("README.md", files);
        Assert.Contains("docs/development.md", files);
        Assert.Contains("docs/walkthrough.md", files);
    }

    [Fact]
    public void Every_relative_link_resolves()
    {
        var violations = DocumentationFiles()
            .SelectMany(file => DocumentationLinks.Check(file, File.ReadAllText(Full(file)), ExistsInRepo))
            .ToArray();

        Assert.True(violations.Length == 0, "Broken documentation links:\n" + string.Join('\n', violations));
    }

    [Fact]
    public void Every_diagram_has_its_light_and_dark_image()
    {
        var sources = Directory.Exists(Full(DocumentationLinks.DiagramDirectory))
            ? Directory.GetFiles(Full(DocumentationLinks.DiagramDirectory), "*.mmd")
                .Select(p => $"{DocumentationLinks.DiagramDirectory}/{Path.GetFileName(p)}")
                .Order(StringComparer.Ordinal)
                .ToArray()
            : [];
        Assert.NotEmpty(sources);

        var violations = DocumentationLinks.MissingDiagramImages(sources, ExistsInRepo);

        Assert.True(violations.Count == 0, "Diagrams without images:\n" + string.Join('\n', violations));
    }

    [Theory]
    [InlineData("README.md", "See [the guide](docs/missing.md).", "README.md:1: 'docs/missing.md' does not exist")]
    [InlineData("README.md", "![shot](docs/images/missing.png)", "README.md:1: 'docs/images/missing.png' does not exist")]
    [InlineData( // The dark version of a diagram, in the <picture> the README uses.
        "README.md",
        "<picture>\n  <source media=\"(prefers-color-scheme: dark)\" srcset=\"docs/images/missing-dark.svg\">\n</picture>",
        "README.md:2: 'docs/images/missing-dark.svg' does not exist")]
    [InlineData("README.md", "<img alt=\"x\" src=\"docs/images/missing-light.svg\">", "'docs/images/missing-light.svg' does not exist")]
    [InlineData( // Relative to the linking file, not to the repository root.
        "docs/walkthrough.md", "[guide](development.md#stop) and [old](README.md)", "docs/walkthrough.md:1: 'README.md' does not exist")]
    [InlineData("docs/a.md", "[outside](../../elsewhere.md)", "'../../elsewhere.md' does not exist")]
    public void A_planted_broken_link_is_reported(string file, string text, string expected)
    {
        var violations = DocumentationLinks.Check(file, text, Planted);

        Assert.True(
            violations.Any(v => v.Contains(expected, StringComparison.Ordinal)),
            $"Expected a violation containing \"{expected}\"; got:\n" + string.Join('\n', violations));
    }

    [Theory]
    [InlineData("[site](https://example.com/missing.md) and [mail](mailto:someone@example.com)")]
    [InlineData("[same page](#quick-start)")]
    [InlineData("[anchor in another file](docs/development.md#run-the-roles-from-source)")]
    [InlineData("[up and back](docs/../README.md)")]
    [InlineData("`[in code](docs/missing.md)`")]
    [InlineData("```md\n[in a fence](docs/missing.md)\n```")]
    public void Links_that_resolve_or_are_not_checked_pass(string text)
    {
        Assert.Empty(DocumentationLinks.Check("README.md", text, Planted));
    }

    [Fact]
    public void A_planted_diagram_without_its_image_is_reported()
    {
        var violations = DocumentationLinks.MissingDiagramImages(
            ["docs/diagrams/system.mmd", "docs/diagrams/new.mmd"],
            path => path is "docs/images/system-light.svg" or "docs/images/system-dark.svg" or "docs/images/new-light.svg");

        Assert.Equal(
            ["docs/diagrams/new.mmd: its image docs/images/new-dark.svg does not exist (run scripts/render-diagrams.sh)"],
            violations);
    }

    /// <summary>The files a planted text may link to.</summary>
    private static bool Planted(string path) =>
        path is "README.md" or "docs" or "docs/development.md" or "docs/walkthrough.md";

    private static string[] DocumentationFiles()
    {
        var docs = Directory.Exists(Full("docs"))
            ? Directory.GetFiles(Full("docs"), "*.md", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(RepoLayout.RepoRoot, p).Replace('\\', '/'))
            : [];
        return RootFiles
            .Where(f => File.Exists(Full(f)))
            .Concat(docs)
            .Except(Ignored, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool ExistsInRepo(string path) => File.Exists(Full(path)) || Directory.Exists(Full(path));

    private static string Full(string path) => Path.Combine(RepoLayout.RepoRoot, path.Replace('/', Path.DirectorySeparatorChar));
}
