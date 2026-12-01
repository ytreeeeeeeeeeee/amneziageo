namespace AmneziaGeo.Decl;

/// <summary>
/// The user's saved routing lists and the independent switch on the home screen.
/// </summary>
public sealed record RoutingSelection(bool Enabled, IReadOnlyList<long> ListIds);
