using System.ComponentModel;
using System.Globalization;

namespace Sunder.Package.Agent.Tools.Browser;

internal sealed class BrowserTabHeader : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public BrowserTabHeader(BrowserViewTab tab)
    {
        Key = KeyOf(tab.Target);
        Address = tab.Address;
        Label = LabelFor(tab);
    }

    internal (Guid SessionId, Guid TabId) Key { get; }
    public string Address { get; private set; }
    public string Label { get; private set; }

    internal static (Guid SessionId, Guid TabId) KeyOf(BrowserViewTarget target) =>
        (target.SessionId, target.TabId);

    internal void Update(BrowserViewTab tab)
    {
        var label = LabelFor(tab);
        if (Label == label && Address == tab.Address) return;
        Label = label;
        Address = tab.Address;
        PropertyChanged?.Invoke(this, new(null));
    }

    internal static string LabelFor(BrowserViewTab tab)
    {
        // Titles are supplied by the page. Keep them on one line and keep the
        // address available independently in the toolbar and tab tooltip.
        if (tab.Title is { Length: > 0 } title)
        {
            var label = string.Concat(title.Where(c => !char.IsControl(c)
                && char.GetUnicodeCategory(c) != UnicodeCategory.Format)).Trim();
            if (label.Length > 0) return label;
        }
        if (tab.IsPreview) return "Workspace preview";
        return Uri.TryCreate(tab.Address, UriKind.Absolute, out var address) && address.Host.Length > 0
            ? address.Host : "Browser tab";
    }
}

internal sealed class BrowserTabRow(BrowserTabActivity activity)
{
    internal BrowserTabActivity Activity => activity;
    public string Label { get; } = BrowserTabHeader.LabelFor(activity.Tab);
    public string Location => activity.Tab.IsPreview ? "Workspace preview" : activity.Tab.Address;
    public bool CanStop => activity.StoppableAction.HasValue;
}
