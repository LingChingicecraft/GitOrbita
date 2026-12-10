using System;
using System.Collections.Generic;
using System.Linq;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

/// <summary>
/// The refs-based key used by <see cref="TreeClosureCache"/>. Both the
/// command classifier and background prewarm must build the exact same key
/// for a cache hit.
/// </summary>
public static class ContentClosureKey
{
    public static string Build(
        RepoSnapshot snapshot,
        IReadOnlyList<StashInfo> stashes,
        int maxCommits)
    {
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(snapshot.HeadAddress))
        {
            refs["HEAD"] = snapshot.HeadAddress;
        }

        foreach (var branch in snapshot.LocalBranches.Concat(snapshot.RemoteBranches))
        {
            if (branch.Name.EndsWith("/HEAD", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            refs[branch.Name] = branch.Address;
        }

        foreach (var tag in snapshot.Tags)
        {
            refs["refs/tags/" + tag.Name] = tag.Address;
        }

        if (stashes.Count > 0)
        {
            refs["refs/stash"] = stashes[0].Address;
        }

        return string.Join(
                   "|",
                   refs.Values
                       .Distinct(StringComparer.OrdinalIgnoreCase)
                       .OrderBy(value => value, StringComparer.Ordinal))
               + "#" + maxCommits;
    }
}
