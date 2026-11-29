using AZBStudio.Core.Entities;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// One row of the flattened, virtualized entity tree. Counts are filled in lazily for rows on screen.
/// </summary>
public sealed partial class EntityRowViewModel(EntityPath path) : ViewModelBase
{
    public EntityPath Path { get; } = path;

    public string DisplayName => Path.Name;

    public string FullPath => Path.ToString();

    public EntityKind Kind => Path.Kind;

    public string KindName => Kind.ToString();

    public string KindLetter => Kind switch
    {
        EntityKind.Queue => "Q",
        EntityKind.Topic => "T",
        EntityKind.Subscription => "S",
        _ => "R",
    };

    public bool IsQueue => Kind == EntityKind.Queue;

    public bool IsTopic => Kind == EntityKind.Topic;

    public bool IsSubscription => Kind == EntityKind.Subscription;

    public bool IsRule => Kind == EntityKind.Rule;

    public string ActiveCountText => Counts is { } c ? c.Active.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) : string.Empty;

    /// <summary>Indent level in the flattened tree: queues and topics 0, subscriptions 1, rules 2.</summary>
    public int Depth => Path.Kind switch
    {
        EntityKind.Subscription => 1,
        EntityKind.Rule => 2,
        _ => 0,
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveCountText))]
    public partial EntityRuntimeCounts? Counts { get; set; }

    /// <summary>Greyed out with a "deleted" badge until the user has seen it.</summary>
    [ObservableProperty]
    public partial bool IsRemoved { get; set; }

    /// <summary>Briefly highlighted after a sync adds it.</summary>
    [ObservableProperty]
    public partial bool IsNew { get; set; }
}
