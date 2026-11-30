namespace RdpManager.Core;

public static class ProfileSearch
{
    public static IReadOnlyList<Profile> Filter(
        IEnumerable<Profile> profiles, string query, string? group, bool favorites, bool recent,
        IReadOnlySet<Guid>? connected)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matching = profiles.Where(profile =>
            InGroup(profile.Group, group) &&
            (!favorites || profile.Favorite) &&
            (!recent || profile.LastConnectedAt.HasValue) &&
            (connected is null || connected.Contains(profile.Id)) &&
            terms.All(term => Matches(profile, term)));

        var ordered = recent
            ? matching.OrderByDescending(profile => profile.LastConnectedAt)
                .ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
            : matching.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase);

        return ordered.ToArray();
    }

    public static bool InGroup(string path, string? group) => group is null ||
        path.Equals(group, StringComparison.OrdinalIgnoreCase) ||
        (group.Length > 0 && path.StartsWith(group + "/", StringComparison.OrdinalIgnoreCase));

    private static bool Matches(Profile profile, string term)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return profile.Name.Contains(term, comparison) ||
            profile.Host.Contains(term, comparison) ||
            profile.Tags.Contains(term, comparison) ||
            profile.UserName.Contains(term, comparison);
    }
}
