using System.Text;

namespace RetroImage.Core.FileSystems.Iso9660;

public enum IsoInterchangeLevel
{
    /// <summary>8.3 names, upper-case letters, digits and '_' only. Works with MS-DOS/MSCDEX.</summary>
    Level1 = 1,

    /// <summary>Up to 31 characters, same character set. Not readable by DOS.</summary>
    Level2 = 2,
}

/// <summary>Generates ISO 9660 and Joliet identifiers.</summary>
public static class IsoNames
{
    public const int JolietMaxChars = 64;

    public static bool IsDChar(char c) => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';

    private static string Clean(string s) =>
        new(s.ToUpperInvariant().Where(c => c != ' ').Select(c => IsDChar(c) ? c : '_').ToArray());

    /// <summary>True when <paramref name="identifier"/> (e.g. "README.TXT;1" or "DIR") is valid at <paramref name="level"/>.</summary>
    public static bool IsValid(string identifier, bool isDirectory, IsoInterchangeLevel level)
    {
        if (isDirectory)
        {
            int max = level == IsoInterchangeLevel.Level1 ? 8 : 31;
            return identifier.Length is > 0 && identifier.Length <= max && identifier.All(IsDChar);
        }
        int semi = identifier.IndexOf(';');
        string body = semi < 0 ? identifier : identifier[..semi];
        if (semi >= 0)
        {
            if (!int.TryParse(identifier[(semi + 1)..], out int version) || version is < 1 or > 32767) return false;
        }
        int dot = body.IndexOf('.');
        if (dot < 0 || body.IndexOf('.', dot + 1) >= 0) return false;
        string name = body[..dot], ext = body[(dot + 1)..];
        if (name.Length + ext.Length == 0) return false;
        if (!(name + ext).All(IsDChar)) return false;
        return level == IsoInterchangeLevel.Level1 ? name.Length <= 8 && ext.Length <= 3 : name.Length + ext.Length <= 30;
    }

    /// <summary>
    /// ISO 9660 identifier for a node, unique among <paramref name="used"/>
    /// (files get "NAME.EXT;1", directories "NAME").
    /// </summary>
    public static string MakeIsoName(string longName, bool isDirectory, IsoInterchangeLevel level, ISet<string> used, string? preferred = null)
    {
        if (preferred is not null && IsValid(preferred, isDirectory, level))
        {
            string p = isDirectory ? preferred : (preferred.Contains(';') ? preferred : preferred + ";1");
            if (!used.Contains(p)) return p;
        }

        int maxName = level == IsoInterchangeLevel.Level1 ? 8 : (isDirectory ? 31 : 30);
        string baseName, ext = "";
        if (isDirectory)
        {
            baseName = Clean(longName);
        }
        else
        {
            int dot = longName.LastIndexOf('.');
            baseName = Clean(dot > 0 ? longName[..dot] : longName);
            ext = Clean(dot > 0 ? longName[(dot + 1)..] : "");
            if (level == IsoInterchangeLevel.Level1 && ext.Length > 3) ext = ext[..3];
            if (level == IsoInterchangeLevel.Level2 && ext.Length > 10) ext = ext[..10];
            maxName = level == IsoInterchangeLevel.Level1 ? 8 : 30 - ext.Length;
        }
        if (baseName.Length == 0) baseName = isDirectory ? "DIR" : "FILE";

        string Compose(string b) => isDirectory ? b : $"{b}.{ext};1";

        string first = Compose(baseName.Length > maxName ? baseName[..maxName] : baseName);
        if (!used.Contains(first)) return first;

        for (int n = 1; n < 1_000_000; n++)
        {
            string suffix = n.ToString("D2");
            int keep = Math.Max(0, maxName - suffix.Length);
            string candidate = Compose((baseName.Length > keep ? baseName[..keep] : baseName) + suffix);
            if (!used.Contains(candidate)) return candidate;
        }
        throw new IOException("Unable to generate a unique ISO 9660 name.");
    }

    /// <summary>Joliet identifier: up to 64 UCS-2 characters, no * / : ; ? \</summary>
    public static string MakeJolietName(string longName, bool isDirectory, ISet<string> used)
    {
        var cleaned = new StringBuilder();
        foreach (char c in longName)
            cleaned.Append(c < 0x20 || "*/:;?\\".Contains(c) ? '_' : c);
        string name = cleaned.ToString();
        if (name.Length == 0) name = "_";

        string Fit(string n, string suffix)
        {
            if (n.Length + suffix.Length <= JolietMaxChars) return InsertSuffix(n, suffix);
            int dot = isDirectory ? -1 : n.LastIndexOf('.');
            string ext = dot > 0 && n.Length - dot <= 16 ? n[dot..] : "";
            string stem = ext.Length > 0 ? n[..dot] : n;
            stem = stem[..Math.Max(1, JolietMaxChars - ext.Length - suffix.Length)];
            return stem + suffix + ext;
        }

        string InsertSuffix(string n, string suffix)
        {
            if (suffix.Length == 0) return n;
            int dot = isDirectory ? -1 : n.LastIndexOf('.');
            return dot > 0 ? n[..dot] + suffix + n[dot..] : n + suffix;
        }

        string first = Fit(name, "");
        if (!used.Contains(first)) return first;
        for (int n = 1; n < 1_000_000; n++)
        {
            string candidate = Fit(name, $" ({n})");
            if (!used.Contains(candidate)) return candidate;
        }
        throw new IOException("Unable to generate a unique Joliet name.");
    }

    /// <summary>Sort key per ISO 9660 9.3: name, then extension, padded comparisons, then version (descending).</summary>
    public static int CompareIso(string a, string b)
    {
        static (string Name, string Ext) Split(string id)
        {
            int semi = id.IndexOf(';');
            string body = semi < 0 ? id : id[..semi];
            int dot = body.IndexOf('.');
            return dot < 0 ? (body, "") : (body[..dot], body[(dot + 1)..]);
        }
        var (an, ae) = Split(a);
        var (bn, be) = Split(b);
        int c = ComparePadded(an, bn);
        return c != 0 ? c : ComparePadded(ae, be);
    }

    private static int ComparePadded(string a, string b)
    {
        int len = Math.Max(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            char ca = i < a.Length ? a[i] : ' ';
            char cb = i < b.Length ? b[i] : ' ';
            if (ca != cb) return ca.CompareTo(cb);
        }
        return 0;
    }
}
