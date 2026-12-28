using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Sunder.Package.Agent.Shared.PackageViews;
using Xunit;

namespace Sunder.Package.Agent.Presentation.Tests;

public sealed class BrowserMarkdownRendererTests
{
    [AvaloniaFact]
    public void TranscriptRendersStyledSelectableTextWithInertLinksAndImages()
    {
        var renderer = BrowserMarkdownRenderer.Create();
        renderer.SourceBuilder = new TranscriptBuffer().Append("""
            # Answer

            A **bold** and *italic* answer with `code` &amp; [docs](https://example.org/docs).

            - one
            - two

            > quoted

            ```
            value < 100
            ```

            ![diagram](https://example.org/image.png) [local](file:///private/canary)
            """);
        var runs = Assert.IsType<InlineCollection>(renderer.Inlines);
        var text = runs.Text!;
        Assert.All(runs, item => Assert.IsType<Run>(item));
        Assert.Contains(runs.OfType<Run>(), run => run.Text == "bold" && run.FontWeight == FontWeight.SemiBold);
        Assert.Contains(runs.OfType<Run>(), run => run.Text == "italic" && run.FontStyle == FontStyle.Italic);
        Assert.Contains("code & docs (https://example.org/docs)", text, StringComparison.Ordinal);
        Assert.Contains("• one\n• two", text, StringComparison.Ordinal);
        Assert.Contains("│ quoted", text, StringComparison.Ordinal);
        Assert.Contains("value < 100", text, StringComparison.Ordinal);
        Assert.Contains("diagram local", text, StringComparison.Ordinal);
        Assert.DoesNotContain("image.png", text, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", text, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void SelectionDefersStreamingAndReplacementReleasesTheOldBuffer()
    {
        var renderer = BrowserMarkdownRenderer.Create();
        var first = new TranscriptBuffer().Append("first");
        renderer.SourceBuilder = first;
        renderer.SelectionEnd = 3;
        Assert.True(renderer.CanCopy);
        first.Append(" **second**");
        Assert.Equal("first", renderer.RenderedSource);
        renderer.SelectionEnd = 0;
        renderer.ResumeDeferredRender();
        Assert.Equal("first second", renderer.Inlines!.Text);
        var next = new TranscriptBuffer().Append("next");
        renderer.SourceBuilder = next;
        first.Clear();
        Assert.Equal("next", renderer.RenderedSource);
        renderer.SourceBuilder = null;
        next.Append("detached");
        Assert.Equal("", renderer.RenderedSource);
    }

    [AvaloniaFact]
    public void FormattingBudgetPreservesTheWholeMessageAndAllowsLaterFormatting()
    {
        var renderer = BrowserMarkdownRenderer.Create();
        foreach (var large in new[] { new string('x', 32769), string.Concat(Enumerable.Repeat("x **bold** ", 600)) })
        {
            renderer.SourceBuilder = new TranscriptBuffer().Append(large);
            Assert.Equal(large, renderer.Text);
            renderer.SourceBuilder = new TranscriptBuffer().Append("**again**");
            Assert.Equal("again", renderer.Inlines!.Text);
        }
    }
}
