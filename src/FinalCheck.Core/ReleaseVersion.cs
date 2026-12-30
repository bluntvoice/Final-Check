using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FinalCheck.Core;

/// <summary>Precedence per scripts/version.ps1. Build metadata does not participate.</summary>
public sealed partial class ReleaseVersion
{
    private readonly long[] core = new long[3];
    private readonly string[] identifiers;
    public string Value { get; }
    public bool IsPrerelease => identifiers.Length != 0;

    private ReleaseVersion(string value, string prerelease)
    {
        Value = value;
        identifiers = prerelease.Length == 0 ? [] : prerelease.Split('.');
    }

    [GeneratedRegex(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z", RegexOptions.NonBacktracking)]
    private static partial Regex Pattern();

    public static bool TryParse(string? value, [NotNullWhen(true)] out ReleaseVersion? version)
    {
        version = null;
        if (value is null) return false;
        var match = Pattern().Match(value);
        if (!match.Success) return false;
        var parsed = new ReleaseVersion(value, match.Groups[4].Value);
        for (var i = 0; i < parsed.core.Length; i++)
            if (!long.TryParse(match.Groups[i + 1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed.core[i]))
                return false;
        if (parsed.identifiers.Any(id => id.Length > 1 && id[0] == '0' && id.All(char.IsAsciiDigit)))
            return false;
        version = parsed;
        return true;
    }

    public int ComparePrecedence(ReleaseVersion other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var order = core.AsSpan().SequenceCompareTo(other.core);
        if (order != 0) return order;
        if (IsPrerelease != other.IsPrerelease) return IsPrerelease ? -1 : 1;
        for (var i = 0; i < Math.Min(identifiers.Length, other.identifiers.Length); i++)
        {
            var left = identifiers[i];
            var right = other.identifiers[i];
            var numeric = left.All(char.IsAsciiDigit);
            if (numeric != right.All(char.IsAsciiDigit)) return numeric ? -1 : 1;
            // Numeric identifiers have no leading zeros and may exceed Int64.
            if (numeric && left.Length != right.Length) return left.Length.CompareTo(right.Length);
            order = string.CompareOrdinal(left, right);
            if (order != 0) return order;
        }
        return identifiers.Length.CompareTo(other.identifiers.Length);
    }
}
