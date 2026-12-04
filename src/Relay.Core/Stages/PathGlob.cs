using System.Text;
using System.Text.RegularExpressions;

namespace Relay.Core.Stages;

/// <summary>
/// Path globs as the planner writes a target's paths, relative to the checkout with forward slashes: <c>*</c> matches
/// within one folder, <c>**</c> across folders, <c>?</c> one character. A path without wildcards names a file or a
/// folder and everything under it, as in .gitignore and CODEOWNERS. Case-insensitive, as on Windows checkouts.
/// </summary>
internal static class PathGlob
{
    public static bool Matches(string glob, string path) =>
        Regex.IsMatch(path.Replace('\\', '/'), ToRegex(glob), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>A path as git prints it: forward slashes, relative, without a leading "./" or "/".</summary>
    public static string Normalize(string path)
    {
        var p = path.Trim().Replace('\\', '/');
        return p.StartsWith("./", StringComparison.Ordinal) ? p[2..] : p.TrimStart('/');
    }

    private static string ToRegex(string glob)
    {
        var g = Normalize(glob);
        if (g.IndexOfAny(['*', '?']) < 0)
        {
            return "^" + Regex.Escape(g.TrimEnd('/')) + "(/.*)?$";
        }

        if (g.EndsWith('/'))
        {
            g += "**";
        }

        var regex = new StringBuilder("^");
        for (var i = 0; i < g.Length; i++)
        {
            if (g[i] == '*' && i + 1 < g.Length && g[i + 1] == '*')
            {
                // "**/" matches zero or more folders; a final "**" matches everything below.
                var slash = i + 2 < g.Length && g[i + 2] == '/';
                regex.Append(slash ? "(?:.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else
            {
                regex.Append(g[i] switch
                {
                    '*' => "[^/]*",
                    '?' => "[^/]",
                    _ => Regex.Escape(g[i].ToString()),
                });
            }
        }

        return regex.Append('$').ToString();
    }
}
