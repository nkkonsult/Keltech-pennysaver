using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pennysaver.Core.Storage;

public static partial class Slug
{
    [GeneratedRegex("-{2,}")]
    private static partial Regex MultiDash();

    /// <summary>Segment de chemin S3 : minuscules ascii, accents translittérés, [a-z0-9-] uniquement.</summary>
    public static string Make(string s)
    {
        var norm = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(norm.Length);
        foreach (var c in norm)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            var lower = char.ToLowerInvariant(c);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(lower);
            else if (lower is ' ' or '-' or '_' or '.' or '/') sb.Append('-');
        }
        var slug = MultiDash().Replace(sb.ToString(), "-").Trim('-');
        return slug.Length == 0 ? "sans-nom" : slug[..Math.Min(slug.Length, 80)];
    }

    private static readonly char[] Interdits = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>Nom de fichier sûr : caractères interdits et de contrôle → '_', tronqué à 100.</summary>
    public static string FileName(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(char.IsControl(c) || Interdits.Contains(c) ? '_' : c);
        var name = sb.ToString().Trim();
        if (name.Length == 0) name = "na";
        return name[..Math.Min(name.Length, 100)];
    }
}
