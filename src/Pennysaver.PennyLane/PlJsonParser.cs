using System.Globalization;
using System.Text.Json;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane;

/// <summary>Parse défensif des réponses PennyLane (formes prouvées POC, docs/03) :
/// enveloppes optionnelles, journal string OU objet, dates tolérantes.</summary>
internal static class PlJsonParser
{
    // ---------- Pages offset v1 : { items, total_items, current_page, total_pages } ----------

    public static PlPage<PlCompanySummary> PageCompanies(JsonElement racine) =>
        Page(racine, e => new PlCompanySummary(LireLong(e, "id"), LireString(e, "name")));

    public static PlPage<PlLedgerEntry> PageLedgerEntries(JsonElement racine) =>
        Page(racine, LedgerEntry);

    private static PlPage<T> Page<T>(JsonElement racine, Func<JsonElement, T> mappe)
    {
        var items = new List<T>();
        if (racine.ValueKind == JsonValueKind.Object
            && racine.TryGetProperty("items", out var tableau)
            && tableau.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in tableau.EnumerateArray())
            {
                items.Add(mappe(element));
            }
        }

        return new PlPage<T>(
            items,
            LireIntOuNull(racine, "total_items"),
            LireIntOuNull(racine, "current_page"),
            LireIntOuNull(racine, "total_pages"));
    }

    // ---------- Exercices : tableau nu OU {items:[...]} OU {fiscal_years:[...]} ----------

    public static IReadOnlyList<PlFiscalYear> FiscalYears(JsonElement racine)
    {
        JsonElement tableau;
        if (racine.ValueKind == JsonValueKind.Array)
        {
            tableau = racine;
        }
        else if (racine.ValueKind == JsonValueKind.Object
                 && racine.TryGetProperty("items", out var items)
                 && items.ValueKind == JsonValueKind.Array)
        {
            tableau = items;
        }
        else if (racine.ValueKind == JsonValueKind.Object
                 && racine.TryGetProperty("fiscal_years", out var enveloppe)
                 && enveloppe.ValueKind == JsonValueKind.Array)
        {
            tableau = enveloppe;
        }
        else
        {
            return [];
        }

        var resultat = new List<PlFiscalYear>();
        foreach (var e in tableau.EnumerateArray())
        {
            resultat.Add(new PlFiscalYear(
                LireLong(e, "id"),
                LireDateOnly(e, "start") ?? default,
                LireDateOnly(e, "finish") ?? default,
                LireString(e, "status")));
        }

        return resultat;
    }

    // ---------- Exports asynchrones : forme plate OU enveloppée ----------
    // FEC : enveloppe "fec_export". AGL : forme PLATE constatée (docs/03 §9),
    // enveloppe "analytical_general_ledger_export" tolérée par symétrie avec le FEC.

    public static PlFecExportJob FecExportJob(JsonElement racine) =>
        ExportJob(racine, "fec_export");

    public static PlFecExportJob AglExportJob(JsonElement racine) =>
        ExportJob(racine, "analytical_general_ledger_export");

    private static PlFecExportJob ExportJob(JsonElement racine, string nomEnveloppe)
    {
        var e = racine;
        if (racine.ValueKind == JsonValueKind.Object
            && racine.TryGetProperty(nomEnveloppe, out var enveloppe)
            && enveloppe.ValueKind == JsonValueKind.Object)
        {
            e = enveloppe;
        }

        return new PlFecExportJob(LireLong(e, "id"), LireString(e, "status"), LireString(e, "file_url"));
    }

    // ---------- GED dms/files : { items, has_more, next_cursor } (docs/03 §9) ----------

    public static PlCursorPage<PlDmsFile> DmsFilesPage(JsonElement racine)
    {
        var items = new List<PlDmsFile>();
        if (racine.ValueKind == JsonValueKind.Object
            && racine.TryGetProperty("items", out var tableau)
            && tableau.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in tableau.EnumerateArray())
            {
                items.Add(DmsFile(e));
            }
        }

        var hasMore = racine.ValueKind == JsonValueKind.Object
                      && racine.TryGetProperty("has_more", out var hm)
                      && hm.ValueKind == JsonValueKind.True;

        return new PlCursorPage<PlDmsFile>(items, hasMore, LireString(racine, "next_cursor"));
    }

    private static PlDmsFile DmsFile(JsonElement e)
    {
        // "parent_folder" : objet imbriqué {id} → ParentFolderId nullable.
        long? parentFolderId = null;
        if (e.ValueKind == JsonValueKind.Object
            && e.TryGetProperty("parent_folder", out var dossier)
            && dossier.ValueKind == JsonValueKind.Object)
        {
            parentFolderId = LireLongOuNull(dossier, "id");
        }

        return new PlDmsFile(
            LireLong(e, "id"),
            LireString(e, "name"),
            LireString(e, "path"),
            parentFolderId,
            LireString(e, "url"),
            LireDateTimeOffset(e, "created_at"),
            LireDateTimeOffset(e, "updated_at"));
    }

    // ---------- Écriture comptable ----------

    public static PlLedgerEntry LedgerEntry(JsonElement e)
    {
        // "journal" : string OU objet {code, label} → on mappe vers le code.
        string? journal = null;
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("journal", out var j))
        {
            journal = j.ValueKind switch
            {
                JsonValueKind.String => j.GetString(),
                JsonValueKind.Object => LireString(j, "code") ?? LireString(j, "label"),
                _ => null,
            };
        }

        PlAttachment? piece = null;
        if (e.ValueKind == JsonValueKind.Object
            && e.TryGetProperty("attachment", out var attachement)
            && attachement.ValueKind == JsonValueKind.Object)
        {
            piece = new PlAttachment(LireString(attachement, "filename"), LireString(attachement, "url"));
        }

        return new PlLedgerEntry(
            LireLong(e, "id"),
            LireDateOnly(e, "date"),
            LireString(e, "label"),
            LireString(e, "invoice_number"),
            LireString(e, "piece_number"),
            journal,
            piece);
    }

    // ---------- Changelog v2 : { items, has_more, next_cursor } ----------

    public static PlChangelogPage ChangelogPage(JsonElement racine)
    {
        var items = new List<PlChangelogItem>();
        if (racine.ValueKind == JsonValueKind.Object
            && racine.TryGetProperty("items", out var tableau)
            && tableau.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in tableau.EnumerateArray())
            {
                items.Add(new PlChangelogItem(
                    LireLong(e, "id"),
                    LireString(e, "operation"),
                    LireDateTimeOffset(e, "created_at"),
                    LireDateTimeOffset(e, "updated_at"),
                    LireDateTimeOffset(e, "processed_at")));
            }
        }

        var hasMore = racine.ValueKind == JsonValueKind.Object
                      && racine.TryGetProperty("has_more", out var hm)
                      && hm.ValueKind == JsonValueKind.True;

        return new PlChangelogPage(items, hasMore, LireString(racine, "next_cursor"));
    }

    // ---------- Helpers tolérants ----------

    private static long LireLong(JsonElement e, string nom) => LireLongOuNull(e, nom) ?? 0;

    private static long? LireLongOuNull(JsonElement e, string nom)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nom, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            {
                return n;
            }

            if (v.ValueKind == JsonValueKind.String
                && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
            {
                return s;
            }
        }

        return null;
    }

    private static string? LireString(JsonElement e, string nom)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(nom, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static int? LireIntOuNull(JsonElement e, string nom)
    {
        if (e.ValueKind == JsonValueKind.Object
            && e.TryGetProperty(nom, out var v)
            && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt32(out var n))
        {
            return n;
        }

        return null;
    }

    private static DateOnly? LireDateOnly(JsonElement e, string nom)
    {
        var texte = LireString(e, nom);
        if (string.IsNullOrWhiteSpace(texte))
        {
            return null;
        }

        if (DateOnly.TryParseExact(texte, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        // Tolérance : date-heure complète → on garde la partie date.
        if (DateTimeOffset.TryParse(texte, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            return DateOnly.FromDateTime(dto.Date);
        }

        return null;
    }

    private static DateTimeOffset? LireDateTimeOffset(JsonElement e, string nom)
    {
        var texte = LireString(e, nom);
        if (string.IsNullOrWhiteSpace(texte))
        {
            return null;
        }

        return DateTimeOffset.TryParse(texte, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
            ? dto
            : null;
    }
}
