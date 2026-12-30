using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sunder.Package.Agent.Contracts.Models;
using Sunder.Package.Agent.Runtime;
using Sunder.Package.Agent.Services;
using Xunit;

namespace Sunder.Package.Agent.Presentation.Tests;

internal static class RenderedWorkspaceFixture
{
    internal static void CheckGroupToggle(Window window, string label, ICommand toggle, ListBox list, ListBox other)
    {
        var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Command == toggle);
        Assert.Equal($"{label} ({list.ItemCount})", Assert.Single(button.GetVisualDescendants().OfType<TextBlock>()).Text);
        var chevron = Assert.Single(button.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>());
        Assert.True(chevron.IsEffectivelyVisible && chevron.Stroke is not null);
        var expanded = Assert.IsAssignableFrom<Avalonia.Media.Geometry>(chevron.Data);
        toggle.Execute(null);
        Assert.False(list.IsVisible);
        Assert.True(other.IsVisible);
        Assert.NotNull(chevron.Data);
        Assert.NotSame(expanded, chevron.Data);
        toggle.Execute(null);
        Assert.True(list.IsVisible);
        Assert.Same(expanded, chevron.Data);
    }

    internal static async Task CheckCreationMenuAsync(Window window, string kind, Button refresh,
        ICommand workspace, ICommand global, bool canCreateHere, bool createHere = false)
    {
        var create = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == $"New {kind}");
        Assert.True(refresh.IsEffectivelyVisible && refresh.IsEffectivelyEnabled && create.IsEffectivelyEnabled);
        Assert.InRange(refresh.Bounds.Width, 32, 44);
        Assert.Equal(refresh.Bounds.Height, create.Bounds.Height);
        Assert.Equal(refresh.Bounds.Y, create.Bounds.Y);
        Assert.True(refresh.Bounds.Right < create.Bounds.Left);
        var header = Assert.IsType<Grid>(refresh.Parent);
        Assert.Same(header, create.Parent);
        var title = Assert.Single(header.GetVisualDescendants().OfType<TextBlock>(),
            block => string.Equals(block.Text, kind + "s", StringComparison.OrdinalIgnoreCase));
        var end = title.TranslatePoint(new Point(title.Bounds.Width, title.Bounds.Height / 2), header)!.Value;
        Assert.InRange(end.X, 64, refresh.Bounds.Left);
        Assert.InRange(end.Y, refresh.Bounds.Top, refresh.Bounds.Bottom);
        Assert.True(create.Bounds.Right <= header.Bounds.Width);
        var menu = Assert.IsType<MenuFlyout>(create.Flyout);
        await Click(create);
        Assert.True(menu.IsOpen);
        var items = window.GetVisualDescendants().OfType<MenuItem>().Where(i => i.IsEffectivelyVisible).ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal($"Workspace {kind}", items[0].Header);
        Assert.Same(workspace, items[0].Command);
        Assert.Equal(canCreateHere, items[0].IsEffectivelyEnabled);
        Assert.Equal($"Global {kind}", items[1].Header);
        Assert.Same(global, items[1].Command);
        Assert.True(items[1].IsEffectivelyEnabled);
        if (canCreateHere && !createHere) UiCapture.Save(window, $"{kind}-new");
        if (createHere) await Click(items[0]);
        else menu.Hide();
        Assert.False(menu.IsOpen);

        async Task Click(Control target)
        {
            var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
            window.MouseMove(center);
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
        }
    }

    internal sealed class FailOnceWorkspaceGateway(IAgentWorkspaceGateway inner)
        : IAgentWorkspaceGateway
    {
        private int _initializeCount;

        public int InitializeCount => Volatile.Read(ref _initializeCount);
        public TaskCompletionSource FirstInitializationStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FailFirstInitialization { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action? WorkspacesChanged
        {
            add => inner.WorkspacesChanged += value;
            remove => inner.WorkspacesChanged -= value;
        }
        public IReadOnlyList<AgentWorkspaceRecord> ListWorkspaces() => inner.ListWorkspaces();
        public AgentWorkspaceRecord? GetWorkspace(string workspaceId) => inner.GetWorkspace(workspaceId);
        public AgentWorkspaceRecord CreateWorkspace(string displayName) => inner.CreateWorkspace(displayName);
        public void SaveWorkspace(string workspaceId, string displayName, string? description)
            => inner.SaveWorkspace(workspaceId, displayName, description);
        public void SaveWorkspaceAggregate(
            string workspaceId,
            string displayName,
            string? description,
            IReadOnlyList<AgentWorkspacePathRecord> paths,
            IReadOnlyList<AgentWorkspaceDocumentRecord> documents,
            string? executionTargetId)
            => inner.SaveWorkspaceAggregate(
                workspaceId,
                displayName,
                description,
                paths,
                documents,
                executionTargetId);
        public Task DeleteWorkspaceAsync(string workspaceId, CancellationToken cancellationToken = default)
            => inner.DeleteWorkspaceAsync(workspaceId, cancellationToken);
        public IReadOnlyList<AgentWorkspaceBindingRecord> ListBindings(string workspaceId)
            => inner.ListBindings(workspaceId);
        public AgentWorkspaceBindingRecord SavePrimaryExecutionBinding(
            string workspaceId,
            string contributionId,
            string displayRole = AgentWorkspaceBindingRoles.PrimaryExecutionTarget)
            => inner.SavePrimaryExecutionBinding(workspaceId, contributionId, displayRole);
        public async Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _initializeCount) == 1)
            {
                FirstInitializationStarted.TrySetResult();
                await FailFirstInitialization.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("Injected startup failure.");
            }

            await inner.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
