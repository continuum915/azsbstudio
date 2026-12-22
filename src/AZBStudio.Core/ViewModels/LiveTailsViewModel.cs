using System.Collections.ObjectModel;
using AZBStudio.Core.Entities;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// A connection's live tails, one per entity. They belong to the connection, not the open entity, so a tail keeps going
/// (and keeps its messages) while you send from another one.
/// </summary>
public sealed class LiveTailsViewModel(LiveTailContext context) : ObservableObject, IAsyncDisposable
{
    private readonly Dictionary<string, LiveTailViewModel> _tails = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The running ones, for the toolbar.</summary>
    public ObservableCollection<LiveTailViewModel> Running { get; } = [];

    public bool IsAnyRunning => Running.Count > 0;

    public LiveTailViewModel For(EntityPath path)
    {
        // Kind too: a topic and a queue can't share a name, but one can be deleted and the other created.
        var key = $"{path.Kind}:{path}";
        if (!_tails.TryGetValue(key, out var tail))
        {
            _tails[key] = tail = new LiveTailViewModel(path, context);
            tail.RunningChanged += (_, _) => OnRunningChanged(tail);
        }

        return tail;
    }

    /// <summary>The entity list changed.</summary>
    internal void RefreshPlans()
    {
        foreach (var tail in _tails.Values)
        {
            tail.RefreshPlan();
        }
    }

    private void OnRunningChanged(LiveTailViewModel tail)
    {
        if (tail.IsRunning && !Running.Contains(tail))
        {
            Running.Add(tail);
        }
        else if (!tail.IsRunning)
        {
            Running.Remove(tail);
        }

        OnPropertyChanged(nameof(IsAnyRunning));
    }

    /// <summary>Stops every tail, all at once, and waits for their temporary subscriptions to be removed.</summary>
    public async ValueTask DisposeAsync() =>
        await Task.WhenAll(_tails.Values.ToList().Select(t => t.DisposeAsync().AsTask())).ConfigureAwait(true);
}
