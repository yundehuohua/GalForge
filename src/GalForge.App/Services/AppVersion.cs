using System.Numerics;
using System.Reflection;

namespace GalForge.App.Services;

public readonly record struct AppVersion(int Major, int Minor, int Patch, string? PreRelease = null) : IComparable<AppVersion>
{
    public string DisplayTag => $"v{this}";

    public override string ToString() =>
        string.IsNullOrEmpty(PreRelease)
            ? $"{Major}.{Minor}.{Patch}"
            : $"{Major}.{Minor}.{Patch}-{PreRelease}";

    public static AppVersion GetCurrent(Assembly? assembly = null)
    {
        var target = assembly ?? typeof(AppVersion).Assembly;
        string? informational = target.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (TryParse(informational, out var parsed))
            return parsed;

        if (target.GetName().Version is { } asmVersion)
        {
            return new AppVersion(
                Math.Max(0, asmVersion.Major),
                Math.Max(0, asmVersion.Minor),
                Math.Max(0, asmVersion.Build));
        }

        return new AppVersion(1, 0, 0);
    }

    public static bool TryParse(string? raw, out AppVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        int plusIndex = s.IndexOf('+');
        if (plusIndex >= 0)
            s = s[..plusIndex];

        if (s.Length == 0)
            return false;

        string? preRelease = null;
        int dashIndex = s.IndexOf('-');
        if (dashIndex >= 0)
        {
            preRelease = s[(dashIndex + 1)..];
            s = s[..dashIndex];
            if (!IsValidPreRelease(preRelease))
                return false;
        }

        string[] coreParts = s.Split('.');
        if (coreParts.Length is < 2 or > 4)
            return false;

        int[] nums = new int[coreParts.Length];
        for (int i = 0; i < coreParts.Length; i++)
        {
            string part = coreParts[i];
            if (part.Length == 0 || !AllDigits(part) || !int.TryParse(part, out int n) || n < 0)
                return false;
            nums[i] = n;
        }

        version = new AppVersion(nums[0], nums[1], nums.Length >= 3 ? nums[2] : 0, preRelease);
        return true;
    }

    public int CompareTo(AppVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        bool thisHasPre = !string.IsNullOrEmpty(PreRelease);
        bool otherHasPre = !string.IsNullOrEmpty(other.PreRelease);
        if (!thisHasPre && !otherHasPre) return 0;
        if (!thisHasPre) return 1;
        if (!otherHasPre) return -1;

        string[] leftParts = PreRelease!.Split('.');
        string[] rightParts = other.PreRelease!.Split('.');
        int common = Math.Min(leftParts.Length, rightParts.Length);
        for (int i = 0; i < common; i++)
        {
            string left = leftParts[i];
            string right = rightParts[i];
            if (string.Equals(left, right, StringComparison.Ordinal))
                continue;

            bool leftNum = AllDigits(left);
            bool rightNum = AllDigits(right);
            if (leftNum && rightNum)
            {
                var lv = BigInteger.Parse(left);
                var rv = BigInteger.Parse(right);
                return lv.CompareTo(rv);
            }
            if (leftNum != rightNum)
                return leftNum ? -1 : 1;

            return string.CompareOrdinal(left, right);
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static bool IsValidPreRelease(string preRelease)
    {
        if (preRelease.Length == 0)
            return false;

        string[] parts = preRelease.Split('.');
        foreach (string part in parts)
        {
            if (part.Length == 0)
                return false;
            foreach (char ch in part)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
                    return false;
            }
        }
        return true;
    }

    private static bool AllDigits(string s)
    {
        foreach (char ch in s)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }
        return s.Length > 0;
    }
}
