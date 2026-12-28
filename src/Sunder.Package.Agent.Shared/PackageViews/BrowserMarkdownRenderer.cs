using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Sunder.Package.Agent.Shared.PackageViews;

public sealed class TranscriptBuffer
{
    private readonly StringBuilder _text = new();
    internal event Action? Changed;
    public int Length => _text.Length;
    public override string ToString() => _text.ToString();

    public TranscriptBuffer Append(string text)
    {
        _text.Append(text);
        Changed?.Invoke();
        return this;
    }

    public void Clear()
    {
        _text.Clear();
        Changed?.Invoke();
    }
}

// The presenter coalesces streaming changes on the UI thread. Keep one text
// selection across blocks and never resolve remote images, HTML or navigations.
internal sealed class BrowserMarkdownRenderer : SelectableTextBlock
{
    private TranscriptBuffer? _source;
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);
    internal static BrowserMarkdownRenderer Create() => new() { Classes = { "transcript-markdown" } };
    internal Task PendingRenderOperations => Task.CompletedTask;
    internal bool IsRendering { get; private set; }
    internal string RenderedSource { get; private set; } = "";
    internal bool HasTerminalRenderFailure => false;
    internal event EventHandler? RenderStateChanged;

    internal TranscriptBuffer? SourceBuilder
    {
        get => _source;
        set
        {
            if (_source is not null) _source.Changed -= ResumeDeferredRender;
            _source = value;
            if (value is not null) value.Changed += ResumeDeferredRender;
            ResumeDeferredRender();
        }
    }

    internal void ResumeDeferredRender()
    {
        if (IsRendering || _source is not null && (CanCopy || IsKeyboardFocusWithin)) return;
        var source = _source?.ToString() ?? "";
        if (source == RenderedSource) return;
        IsRendering = true;
        try
        {
            var formatted = Format(source);
            if (formatted is null)
            {
                Inlines = null;
                Text = source;
            }
            else
            {
                Text = null;
                Inlines = formatted;
            }
            RenderedSource = source;
        }
        finally { IsRendering = false; }
        RenderStateChanged?.Invoke(this, EventArgs.Empty);
    }

    // Bound parsing and layout on the single-threaded client. Preserve the
    // original, selectable source for large or unsupported messages.
    internal static InlineCollection? Format(string source)
    {
        if (source.Length is 0 or > 32768) return null;
        var result = new InlineCollection();
        try
        {
            Blocks(Markdown.Parse(source), 0);
            return result.Count == 0 ? null : result;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        void Blocks(ContainerBlock blocks, int depth)
        {
            if (depth > 16) throw new NotSupportedException();
            var first = true;
            foreach (var block in blocks)
            {
                if (!first) Write(blocks is ListBlock ? "\n" : "\n\n");
                first = false;
                switch (block)
                {
                    case ListItemBlock item:
                        Write(blocks is ListBlock { IsOrdered: true } ? $"{item.Order}. " : "• ");
                        Blocks(item, depth + 1);
                        break;
                    case QuoteBlock quote:
                        Write("│ ");
                        Blocks(quote, depth + 1);
                        break;
                    case ContainerBlock nested:
                        Blocks(nested, depth + 1);
                        break;
                    case CodeBlock code:
                        Write(code.Lines.ToString(), code: true);
                        break;
                    case ThematicBreakBlock:
                        Write("────────");
                        break;
                    case LeafBlock { Inline: { } inline }:
                        Spans(inline, block is HeadingBlock, false, depth);
                        break;
                    default:
                        throw new NotSupportedException();
                }
            }
        }

        void Spans(ContainerInline container, bool bold, bool italic, int depth)
        {
            if (depth > 32) throw new NotSupportedException();
            for (var span = container.FirstChild; span is not null; span = span.NextSibling)
            {
                switch (span)
                {
                    case LiteralInline text: Write(text.Content.ToString(), bold, italic); break;
                    case CodeInline code: Write(code.Content, code: true); break;
                    case LineBreakInline: Write("\n"); break;
                    case HtmlEntityInline entity: Write(entity.Transcoded.ToString(), bold, italic); break;
                    case HtmlInline html: Write(html.Tag); break;
                    case AutolinkInline address: Write(address.Url); break;
                    case EmphasisInline emphasis:
                        Spans(emphasis, bold || emphasis.DelimiterCount >= 2, italic || emphasis.DelimiterCount != 2, depth + 1);
                        break;
                    case LinkInline link:
                        Spans(link, bold, italic, depth + 1);
                        if (!link.IsImage && Uri.TryCreate(link.Url, UriKind.Absolute, out var uri)
                            && uri is { Scheme: "https" or "http", UserInfo.Length: 0 })
                            Write($" ({link.Url})");
                        break;
                    default:
                        throw new NotSupportedException();
                }
            }
        }

        void Write(string text, bool bold = false, bool italic = false, bool code = false)
        {
            if (result.Count == 1024) throw new NotSupportedException();
            var run = new Run(text);
            if (bold) run.FontWeight = FontWeight.SemiBold;
            if (italic) run.FontStyle = FontStyle.Italic;
            if (code) run.FontFamily = new FontFamily("Menlo,Consolas,monospace");
            result.Add(run);
        }
    }
}
