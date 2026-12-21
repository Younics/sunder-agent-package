using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Sdk.Packaging;

namespace Sunder.Package.Agent.Shared.Importing;

[SunderPackageCodeRole(SunderPackageCodeRole.App)]
public sealed class ImportChoice : ObservableObject
{
    private readonly Action _changed;
    private bool _isSelected = true;

    internal ImportChoice(ImportCandidate item, Action changed)
    {
        _changed = changed;
        Key = item.Key;
        Name = item.Name;
        Source = item.Source;
        ReplacesExisting = item.ReplacesExisting;
    }

    internal string Key { get; }
    public string Name { get; }
    public string Source { get; }
    public bool ReplacesExisting { get; }
    public bool IsSelected
    {
        get => _isSelected;
        set { if (SetProperty(ref _isSelected, value)) _changed(); }
    }
}

[SunderPackageCodeRole(SunderPackageCodeRole.App)]
public sealed partial class ImportReview : ObservableObject
{
    private readonly Func<Guid, IReadOnlyList<int>, Task> _apply;
    private readonly Func<Guid, Task> _discard;
    private readonly Action _close;
    private readonly Guid _id;
    private bool _closed, _selecting;
    private int[] _selected = [];

    internal ImportReview(string title, ImportPreview preview, Func<Guid, IReadOnlyList<int>, Task> apply,
        Func<Guid, Task> discard, Action close)
    {
        _id = preview.Id;
        Title = title;
        Details = DescribeSkipped(preview);
        _apply = apply;
        _discard = discard;
        _close = close;
        Items = preview.Items.Select(item => new ImportChoice(item, UpdateSelection)).ToArray();
        UpdateSelection();
    }

    public string Title { get; }
    public string Details { get; }
    public bool HasDetails => Details.Length > 0;
    public IReadOnlyList<ImportChoice> Items { get; }
    public string SelectionCount => $"{_selected.Length} of {Items.Count} selected";
    public string Conflict { get; private set; } = "";
    public bool HasConflict => Conflict.Length > 0;
    private bool CanConfirm => !_closed && _selected.Length > 0 && !HasConflict;

    internal static string DescribeSkipped(ImportPreview preview)
    {
        var skipped = preview.Skipped switch
        {
            0 => "",
            1 => "Skipped 1 invalid or conflicting entry.",
            _ => $"Skipped {preview.Skipped} invalid or conflicting entries.",
        };
        return preview.MissingCredentials
            ? $"{skipped} Enter unresolved credential references manually in Sunder.".TrimStart()
            : skipped;
    }

    [RelayCommand]
    private void SelectAll() => Select(true);

    [RelayCommand]
    private void UnselectAll() => Select(false);

    private void Select(bool selected)
    {
        _selecting = true;
        foreach (var item in Items) item.IsSelected = selected;
        _selecting = false;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (_selecting) return;
        _selected = Enumerable.Range(0, Items.Count).Where(i => Items[i].IsSelected).ToArray();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicate = _selected.Select(i => Items[i]).FirstOrDefault(item => !keys.Add(item.Key));
        Conflict = duplicate is null ? "" : $"Choose only one source for “{duplicate.Name}”.";
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(Conflict));
        OnPropertyChanged(nameof(HasConflict));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private Task ConfirmAsync()
    {
        if (!CanConfirm) return Task.CompletedTask;
        _closed = true;
        _close();
        return _apply(_id, _selected);
    }

    [RelayCommand]
    internal Task CancelAsync()
    {
        if (_closed) return Task.CompletedTask;
        _closed = true;
        _close();
        return DiscardAsync(_discard, _id);
    }

    internal static async Task DiscardAsync(Func<Guid, Task> discard, Guid id)
    {
        try { await discard(id).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            // A retired or disconnected owner also expires its staged batch.
        }
    }
}
