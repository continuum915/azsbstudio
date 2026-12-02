namespace AZBStudio.Core.ViewModels;

/// <summary>A small tag shown after an entity's name in the sidebar. Each kind has its own look.</summary>
public abstract record EntityRowTag(string Text);

/// <summary>A subscription's filter summary, such as "SQL" or "3 rules".</summary>
public sealed record FilterRowTag(string Text) : EntityRowTag(Text);

/// <summary>Where messages are auto-forwarded to, such as "→ orders".</summary>
public sealed record ForwardRowTag(string Text) : EntityRowTag(Text);

/// <summary>Added by the latest sync.</summary>
public sealed record NewRowTag() : EntityRowTag("new");

/// <summary>Gone from the namespace since the last sync.</summary>
public sealed record RemovedRowTag() : EntityRowTag("deleted");

/// <summary>Hidden by the user (shown only while "Show hidden" is on), or listed although the filter leaves it out.</summary>
public sealed record HiddenRowTag(string Text, string Reason) : EntityRowTag(Text);
