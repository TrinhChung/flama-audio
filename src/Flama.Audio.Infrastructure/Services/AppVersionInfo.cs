using System;
using System.Globalization;
using System.Reflection;

namespace Flama.Audio.Infrastructure.Services;

public sealed class AppVersionInfo
{
    public const string FallbackVersion = "1.3.0";

    public string CurrentVersion { get; }

    public AppVersionInfo(string? currentVersion = null)
    {
        CurrentVersion = NormalizeOrFallback(currentVersion);
    }

    public static AppVersionInfo FromAssembly(Assembly? assembly) =>
        new(ResolveFromAssembly(assembly));

    public static string ResolveFromAssembly(Assembly? assembly)
    {
        if (assembly == null)
        {
            return FallbackVersion;
        }

        string? informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            string stripped = StripBuildMetadata(informational);
            if (TryParseSemVer(stripped, out _))
            {
                return stripped;
            }
        }

        Version? assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion != null)
        {
            string candidate = $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{Math.Max(0, assemblyVersion.Build)}";
            if (TryParseSemVer(candidate, out _))
            {
                return candidate;
            }
        }

        return FallbackVersion;
    }

    public static bool IsNewerVersion(string currentVersion, string candidateVersion)
    {
        return TryParseSemVer(currentVersion, out SemVer current)
            && TryParseSemVer(candidateVersion, out SemVer candidate)
            && candidate.CompareTo(current) > 0;
    }

    public static bool TryParseSemVer(string? raw, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = StripBuildMetadata(raw!.Trim());
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(1);
        }

        if (trimmed.Length == 0)
        {
            return false;
        }

        int dashIdx = trimmed.IndexOf('-');
        string corePart = dashIdx >= 0 ? trimmed.Substring(0, dashIdx) : trimmed;
        string? preReleasePart = dashIdx >= 0 ? trimmed.Substring(dashIdx + 1) : null;

        if (preReleasePart != null && preReleasePart.Length == 0)
        {
            return false;
        }

        string[] coreSegments = corePart.Split('.');
        if (coreSegments.Length != 3)
        {
            return false;
        }

        if (!TryParseCoreSegment(coreSegments[0], out int major) ||
            !TryParseCoreSegment(coreSegments[1], out int minor) ||
            !TryParseCoreSegment(coreSegments[2], out int patch))
        {
            return false;
        }

        string[]? preReleaseIdentifiers = null;
        if (preReleasePart != null)
        {
            string[] parts = preReleasePart.Split('.');
            foreach (string part in parts)
            {
                if (!IsValidPreReleaseIdentifier(part))
                {
                    return false;
                }
            }
            preReleaseIdentifiers = parts;
        }

        version = new SemVer(major, minor, patch, preReleaseIdentifiers);
        return true;
    }

    private static string NormalizeOrFallback(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return FallbackVersion;
        }

        string stripped = StripBuildMetadata(candidate!.Trim());
        if (stripped.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            stripped = stripped.Substring(1);
        }

        return TryParseSemVer(stripped, out _) ? stripped : FallbackVersion;
    }

    private static string StripBuildMetadata(string raw)
    {
        string trimmed = raw.Trim();
        int plusIdx = trimmed.IndexOf('+');
        return plusIdx >= 0 ? trimmed.Substring(0, plusIdx).Trim() : trimmed;
    }

    private static bool TryParseCoreSegment(string segment, out int value)
    {
        value = 0;
        if (segment.Length == 0)
        {
            return false;
        }

        if (segment.Length > 1 && segment[0] == '0')
        {
            return false;
        }

        for (int i = 0; i < segment.Length; i++)
        {
            if (segment[i] < '0' || segment[i] > '9')
            {
                return false;
            }
        }

        return int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 0;
    }

    private static bool IsValidPreReleaseIdentifier(string identifier)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return false;
        }

        bool allDigits = true;
        for (int i = 0; i < identifier.Length; i++)
        {
            char c = identifier[i];
            bool validChar = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || c == '-';
            if (!validChar)
            {
                return false;
            }

            if (c < '0' || c > '9')
            {
                allDigits = false;
            }
        }

        if (allDigits && identifier.Length > 1 && identifier[0] == '0')
        {
            return false;
        }

        return true;
    }

    public readonly struct SemVer : IComparable<SemVer>
    {
        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public string[]? PreReleaseIdentifiers { get; }
        public bool IsPreRelease => PreReleaseIdentifiers != null && PreReleaseIdentifiers.Length > 0;

        public SemVer(int major, int minor, int patch, string[]? preReleaseIdentifiers)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            PreReleaseIdentifiers = preReleaseIdentifiers;
        }

        public int CompareTo(SemVer other)
        {
            int cmp = Major.CompareTo(other.Major);
            if (cmp != 0) return cmp;

            cmp = Minor.CompareTo(other.Minor);
            if (cmp != 0) return cmp;

            cmp = Patch.CompareTo(other.Patch);
            if (cmp != 0) return cmp;

            if (!IsPreRelease && !other.IsPreRelease) return 0;
            if (!IsPreRelease) return 1;
            if (!other.IsPreRelease) return -1;

            int minLen = Math.Min(PreReleaseIdentifiers!.Length, other.PreReleaseIdentifiers!.Length);
            for (int i = 0; i < minLen; i++)
            {
                string left = PreReleaseIdentifiers[i];
                string right = other.PreReleaseIdentifiers[i];
                if (string.Equals(left, right, StringComparison.Ordinal))
                {
                    continue;
                }

                bool leftNum = long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out long leftVal);
                bool rightNum = long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out long rightVal);

                if (leftNum && rightNum)
                {
                    return leftVal.CompareTo(rightVal);
                }
                if (leftNum != rightNum)
                {
                    return leftNum ? -1 : 1;
                }

                return string.CompareOrdinal(left, right);
            }

            return PreReleaseIdentifiers.Length.CompareTo(other.PreReleaseIdentifiers.Length);
        }
    }
}
