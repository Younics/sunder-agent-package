using System.Text;
using AngleSharp.Dom;

namespace Sunder.Package.Agent.Tools.Web.Services;

internal static class WebPageText
{
    internal static string Render(IElement? body, Uri page, string? title, bool markdown, int limit, CancellationToken token)
    {
        var output = new StringBuilder();
        if (markdown && title is not null) output.Append("# ").Append(title).Append("\n\n");
        var pendingSpace = false;
        if (body is null) return output.ToString().TrimEnd();

        // Walk iteratively: a deeply nested page does not consume the worker's call stack.
        var node = body.FirstChild;
        while (node is not null && output.Length < limit)
        {
            token.ThrowIfCancellationRequested();
            var descend = true;
            if (node is IText text)
            {
                foreach (var value in text.Data)
                {
                    if (char.IsWhiteSpace(value)) { pendingSpace = true; continue; }
                    FlushSpace();
                    if (markdown && value is '\\' or '[' or ']') output.Append('\\');
                    output.Append(value);
                    if (output.Length >= limit) break;
                }
            }
            else if (node is IElement element)
            {
                switch (element.LocalName)
                {
                    case "script" or "style" or "template" or "noscript":
                        descend = false;
                        break;
                    case "pre":
                        Break();
                        output.Append(markdown ? CodeBlock(element.TextContent, "") : element.TextContent);
                        Break();
                        descend = false;
                        break;
                    case "a" when markdown && Link(element) is not null:
                        FlushSpace();
                        output.Append('[');
                        break;
                    case "br":
                        Break();
                        break;
                    default:
                        if (IsBlock(element.LocalName)) Break();
                        break;
                }
            }

            if (descend && node.FirstChild is { } first)
            {
                node = first;
                continue;
            }
            while (node != body)
            {
                if (node is IElement end)
                {
                    if (markdown && end.LocalName == "a" && Link(end) is { } link)
                        output.Append("](").Append(link.AbsoluteUri.Replace("(", "%28").Replace(")", "%29")).Append(')');
                    if (IsBlock(end.LocalName)) Break();
                }
                if (node.NextSibling is not null) break;
                node = node.Parent!;
            }
            node = node == body ? null : node.NextSibling;
        }
        // Preserve the extra character used by the caller to distinguish a full result from a preview.
        return output.Length >= limit ? output.ToString(0, limit) : output.ToString().TrimEnd();

        Uri? Link(IElement anchor)
            => anchor.GetAttribute("href") is { Length: > 0 } href && Uri.TryCreate(page, href, out var uri)
               && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 ? uri : null;

        void FlushSpace()
        {
            if (pendingSpace && output.Length > 0 && output[^1] != '\n') output.Append(' ');
            pendingSpace = false;
        }

        void Break()
        {
            pendingSpace = false;
            if (output.Length > 0 && output[^1] != '\n') output.Append("\n\n");
        }
    }

    internal static string CodeBlock(string code, string language)
    {
        var longest = 0;
        var consecutive = 0;
        foreach (var character in code)
        {
            consecutive = character == '`' ? consecutive + 1 : 0;
            longest = Math.Max(longest, consecutive);
        }
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}{language}\n{code}{(code.EndsWith('\n') ? "" : "\n")}{fence}";
    }

    private static bool IsBlock(string name) => name is "p" or "div" or "li" or "section" or "article"
        or "blockquote" or "tr" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6";
}
