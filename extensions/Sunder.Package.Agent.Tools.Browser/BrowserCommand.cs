using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sunder.Package.Agent.Tools.Browser;

internal sealed record BrowserCommand(string Action, Guid? TabId = null, string? Url = null,
    string? Path = null, string[]? Assets = null, string? Selector = null, string? Text = null,
    int? Width = null, int? Height = null)
{
    internal const string Schema = """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["tabs","open","preview","show","navigate","back","forward","reload","read","click","fill","viewport","screenshot","logs","close"]},
          "tabId":{"type":"string","format":"uuid","description":"Exact tab from this session. Required except for tabs, open and preview."},
          "url":{"type":"string","maxLength":8192,"description":"HTTP(S) URL for open or navigate."},
          "path":{"type":"string","maxLength":512,"description":"For preview: workspace-relative HTML entry file."},
          "assets":{"type":"array","maxItems":24,"items":{"type":"string","maxLength":512},"description":"For preview: exact HTML, CSS, JS or JSON assets to read beside the entry file. No other files are served."},
          "selector":{"type":"string","maxLength":512,"description":"For click or fill: a CSS selector matching one element."},
          "text":{"type":"string","maxLength":8192,"description":"Value for fill. May be empty."},
          "width":{"type":"integer","minimum":200,"maximum":2048},"height":{"type":"integer","minimum":200,"maximum":2048}
        },"required":["action"],"additionalProperties":false}
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static BrowserCommand Parse(string json)
    {
        if (json.Length > 32_768)
            throw new ArgumentException("Browser arguments exceed 32,768 characters.");
        var command = JsonSerializer.Deserialize<BrowserCommand>(json, Json)
            ?? throw new ArgumentException("A browser action is required.");
        command.Validate();
        return command;
    }

    internal void Validate()
    {
        if (Action is not ("tabs" or "open" or "preview" or "show" or "navigate" or "back" or "forward"
            or "reload" or "read" or "click" or "fill" or "viewport" or "screenshot" or "logs" or "close"))
            throw new ArgumentException("Unknown browser action.");
        var needsTab = Action is not ("tabs" or "open" or "preview");
        if (TabId.HasValue != needsTab || TabId == Guid.Empty)
            throw new ArgumentException("Supply the exact tabId only for actions on an existing tab.");
        if ((Url is not null) != (Action is "open" or "navigate")
            || Url is not null && (Url.Length > 8192 || !Uri.TryCreate(Url, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || string.IsNullOrEmpty(uri.Host)))
            throw new ArgumentException("Open and navigate require an absolute HTTP(S) URL without credentials.");
        if ((Path is not null) != (Action == "preview") || Assets is not null && Action != "preview")
            throw new ArgumentException("Only preview accepts a path and assets.");
        if (Action == "preview") BrowserPreview.ValidatePaths(Path!, Assets ?? []);
        if ((Selector is not null) != (Action is "click" or "fill") || Selector is not null
            && (string.IsNullOrWhiteSpace(Selector) || Selector.Length > 512))
            throw new ArgumentException("Click and fill require one CSS selector of up to 512 characters.");
        if ((Text is not null) != (Action == "fill") || Text?.Length > 8192)
            throw new ArgumentException("Only fill accepts text, up to 8,192 characters.");
        if ((Width.HasValue || Height.HasValue) != (Action == "viewport")
            || Action == "viewport" && (Width is not (>= 200 and <= 2048) || Height is not (>= 200 and <= 2048)))
            throw new ArgumentException("Viewport requires width and height between 200 and 2,048 pixels.");
    }
}
