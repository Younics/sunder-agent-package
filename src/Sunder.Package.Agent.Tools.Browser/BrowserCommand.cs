using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sunder.Package.Agent.Tools.Browser;

internal sealed record BrowserCommand(string Action, Guid? TabId = null, string? Url = null,
    string? Path = null, string[]? Assets = null, string? Selector = null, string? Text = null,
    int? Width = null, int? Height = null, string? AssetPathBase = null,
    string? Key = null, string[]? Keys = null)
{
    internal const string Schema = """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["tabs","open","preview","show","navigate","back","forward","reload","read","click","fill","press","viewport","screenshot","logs","close"]},
          "tabId":{"type":"string","format":"uuid","description":"Exact tab from this session. Required except for tabs, open and preview."},
          "url":{"type":"string","maxLength":8192,"description":"HTTP(S) URL for open or navigate, including loopback URLs. Use preview for workspace files."},
          "path":{"type":"string","maxLength":512,"description":"For preview: workspace-relative HTML entry file."},
          "assets":{"type":"array","maxItems":24,"items":{"type":"string","maxLength":512},"description":"For preview: exact HTML, CSS, JS or JSON assets relative to the HTML file's directory by default. For path 'pages/index.html', use 'style.css', or use 'pages/style.css' with assetPathBase 'workspace'. No unlisted files are served."},
          "assetPathBase":{"type":"string","enum":["entry","workspace"],"description":"For preview: choose 'workspace' for asset paths relative to the workspace. Default 'entry' means relative to the HTML file's directory. In both modes assets must be in that directory or below it."},
          "selector":{"type":"string","maxLength":512,"description":"One visible element for click or fill. Optional for press, which defaults to the active element in the page."},
          "key":{"type":"string","pattern":"^(Arrow(Up|Down|Left|Right)|Enter|Escape|Space|[a-z0-9])$","description":"For press: one page key, e.g. ArrowLeft. Sends DOM keydown and keyup inside this tab."},
          "keys":{"type":"array","minItems":1,"maxItems":16,"items":{"type":"string","pattern":"^(Arrow(Up|Down|Left|Right)|Enter|Escape|Space|[a-z0-9])$"},"description":"For press: a short ordered sequence instead of key. Read the returned page before sending more."},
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

    internal IReadOnlyList<(string Name, string Path)> PreviewFiles { get; private set; } = [];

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
            or "reload" or "read" or "click" or "fill" or "press" or "viewport" or "screenshot" or "logs" or "close"))
            throw new ArgumentException("Unknown browser action.");
        var needsTab = Action is not ("tabs" or "open" or "preview");
        if (TabId.HasValue != needsTab || TabId == Guid.Empty)
            throw new ArgumentException("Supply the exact tabId only for actions on an existing tab.");
        if ((Url is not null) != (Action is "open" or "navigate"))
            throw new ArgumentException("Open and navigate require an absolute HTTP(S) URL without credentials.");
        if (Url is { } url)
        {
            if (url.Length > 8192 || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new ArgumentException("Open and navigate require an absolute HTTP(S) URL without credentials.");
            if (uri.IsFile)
                throw new ArgumentException("Use preview with a workspace-relative HTML path for local files.");
            if (uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || string.IsNullOrEmpty(uri.Host))
                throw new ArgumentException("Open and navigate require an absolute HTTP(S) URL without credentials.");
        }
        if ((Path is not null) != (Action == "preview") || Action != "preview" && (Assets is not null || AssetPathBase is not null))
            throw new ArgumentException("Only preview accepts path, assets or assetPathBase.");
        if (Action == "preview")
            PreviewFiles = BrowserPreview.NormalizeFiles(Path!, Assets ?? [], AssetPathBase);
        if (Action != "press" && (Selector is not null) != (Action is "click" or "fill") || Selector is not null
            && (string.IsNullOrWhiteSpace(Selector) || Selector.Length > 512))
            throw new ArgumentException("Click and fill require one CSS selector of up to 512 characters.");
        if (Action == "press"
                ? (Key is null) == (Keys is null) || Key is not null && !BrowserContent.IsPageKey(Key)
                    || Keys is not null && (Keys.Length is < 1 or > 16 || Keys.Any(key => !BrowserContent.IsPageKey(key)))
                : Key is not null || Keys is not null)
            throw new ArgumentException("Press requires either key or 1–16 keys: ArrowUp, ArrowDown, ArrowLeft, ArrowRight, Enter, Escape, Space, a–z or 0–9.");
        if ((Text is not null) != (Action == "fill") || Text?.Length > 8192)
            throw new ArgumentException("Only fill accepts text, up to 8,192 characters.");
        if ((Width.HasValue || Height.HasValue) != (Action == "viewport")
            || Action == "viewport" && (Width is not (>= 200 and <= 2048) || Height is not (>= 200 and <= 2048)))
            throw new ArgumentException("Viewport requires width and height between 200 and 2,048 pixels.");
    }
}
