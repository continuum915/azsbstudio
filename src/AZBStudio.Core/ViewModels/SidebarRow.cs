using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AZBStudio.Core.ViewModels;

/// <summary>A row of the sidebar list: an entity, a name-prefix group, or a section header (Pinned, Topics, Queues).</summary>
public abstract partial class SidebarRow : ViewModelBase
{
    /// <summary>Pixels of indent per tree level.</summary>
    public const double IndentStep = 16;

    /// <summary>How deep the row sits in the tree; 0 at the top of a section.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Indent))]
    public partial int Depth { get; set; }

    public virtual double Indent => Depth * IndentStep;
}

/// <summary>
/// A group of entities whose names share a prefix (<see cref="Navigation.PrefixTree"/>), or a section header.
/// It shows how many entities are under it and how many dead letters they hold, so problems show while it's closed.
/// </summary>
public sealed partial class GroupRowViewModel : SidebarRow
{
    public GroupRowViewModel(string key, string label, string prefix, bool isSection = false)
    {
        Key = key;
        Label = label;
        Prefix = prefix;
        IsSection = isSection;
    }

    /// <summary>Remembers whether the group is open, e.g. "q:company.messages", or "section:q" for a section.</summary>
    public string Key { get; }

    public string Label { get; }

    /// <summary>The full name prefix the group stands for (empty for a section).</summary>
    public string Prefix { get; }

    /// <summary>A section header (Topics, Queues) rather than a name-prefix group.</summary>
    public bool IsSection { get; }

    /// <summary>Whether name-prefix groups can be under it. The pinned section and the flat list's sections only list entities.</summary>
    public bool HoldsGroups => !IsSection || Key is "section:t" or "section:q";

    /// <summary>Whether this groups queues (otherwise topics).</summary>
    public bool IsQueues => Key.StartsWith("q:", StringComparison.Ordinal) || Key == "section:q";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChevronGlyph))]
    public partial bool IsExpanded { get; set; }

    public string ChevronGlyph => IsExpanded ? "▾" : "▸";

    /// <summary>Entities (topics or queues, not subscriptions) in the group.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int EntityCount { get; set; }

    public string CountText => EntityCount.ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>Dead letters in the group, from the counts loaded so far.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeadLetterText), nameof(HasDeadLetters))]
    public partial long DeadLetters { get; set; }

    public bool HasDeadLetters => DeadLetters > 0;

    public string DeadLetterText => DeadLetters > 0 ? EntityRowViewModel.Format(DeadLetters) : string.Empty;

    /// <summary>Entities in the group with routing problems.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem), nameof(ProblemText))]
    public partial int ProblemCount { get; set; }

    public bool HasProblem => ProblemCount > 0;

    public string ProblemText => ProblemCount == 1 ? "1 entity in this group has a routing problem" : $"{ProblemCount} entities in this group have routing problems";

    public string ToolTip => IsSection ? Label : $"{Prefix} · {EntityCount:N0} entities";

    public override double Indent => IsSection ? 0 : base.Indent;
}
