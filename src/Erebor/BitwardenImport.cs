/*
 * Bitwarden import: reads an unencrypted Bitwarden JSON export (personal or organisation) and adds
 * every item to the vault. Folder (or first collection) becomes the project; logins become USER,
 * notes / cards / identities become NOT, SSH keys SSH. Logins whose name says RDP/SSH/VPN/DB get
 * that kind. Password history goes into KeePass entry history. Items already imported are skipped.
 */
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Erebor;

public static partial class BitwardenImport
{
    public sealed record Result(int Added, int Skipped, Dictionary<string, int> ByKind, List<string> Projects);

    public static Result Run(Vault vault, string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
        var root = doc.RootElement;
        if (root.TryGetProperty("encrypted", out var enc) && enc.ValueKind == JsonValueKind.True)
            throw new UserError("Bu dosya şifreli dışa aktarım. Bitwarden'da biçim olarak \".json\" (şifresiz) seçip yeniden dışa aktar.");
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new UserError("Bitwarden JSON dışa aktarımı tanınmadı (items yok).");

        var folders = Names(root, "folders");
        var collections = Names(root, "collections");
        var byKind = new Dictionary<string, int>();
        var projects = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
        int added = 0, skipped = 0;

        vault.Batch(() =>
        {
            foreach (var it in items.EnumerateArray())
            {
                var bwId = Str(it, "id");
                var source = "bitwarden:" + bwId;
                if (bwId.Length > 0 && vault.HasSource(source)) { skipped++; continue; }

                var project = folders.GetValueOrDefault(Str(it, "folderId"), "");
                if (project.Length == 0 && it.TryGetProperty("collectionIds", out var cids) && cids.ValueKind == JsonValueKind.Array)
                    foreach (var c in cids.EnumerateArray())
                        if (collections.TryGetValue(c.GetString() ?? "", out var cn)) { project = cn; break; }
                if (project.Length == 0) project = Vault.DefaultProject;

                var entry = Map(it);
                if (entry == null) { skipped++; continue; }

                var history = new List<(string, DateTime)>();
                if (it.TryGetProperty("passwordHistory", out var ph) && ph.ValueKind == JsonValueKind.Array)
                    foreach (var h in ph.EnumerateArray().Reverse())
                    {
                        var pw = Str(h, "password");
                        if (pw.Length > 0) history.Add((pw, Date(h, "lastUsedDate") ?? DateTime.UtcNow));
                    }

                vault.AddImported(project, entry, source, Date(it, "creationDate"), Date(it, "revisionDate"), history);
                added++;
                byKind[entry.Type] = byKind.GetValueOrDefault(entry.Type) + 1;
                projects.Add(project);
            }
        });
        return new Result(added, skipped, byKind, projects.ToList());
    }

    private static EntryIn? Map(JsonElement it)
    {
        var name = Str(it, "name");
        if (name.Length == 0) name = "(adsız)";
        var notes = Str(it, "notes");
        var fav = it.TryGetProperty("favorite", out var f) && f.ValueKind == JsonValueKind.True;
        var fields = new List<FieldIn>();
        string kind;

        switch (it.TryGetProperty("type", out var t) && t.TryGetInt32(out var ti) ? ti : 0)
        {
            case 1: // login
            {
                var login = it.GetProperty("login");
                var uris = login.TryGetProperty("uris", out var u) && u.ValueKind == JsonValueKind.Array
                    ? u.EnumerateArray().Select(x => Str(x, "uri")).Where(x => x.Length > 0).ToList()
                    : [];
                kind = GuessKind(name, uris.FirstOrDefault());
                Add(fields, "Kullanıcı", Str(login, "username"));
                Add(fields, "Parola", Str(login, "password"), true);
                if (uris.Count > 0)
                {
                    var first = uris[0];
                    if (kind is "RDP" or "SSH" or "DB" && !first.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        var hp = Regex.Replace(first, "^[a-z0-9+.-]+://", "", RegexOptions.IgnoreCase).TrimEnd('/');
                        var at = hp.LastIndexOf('@');
                        if (at >= 0) hp = hp[(at + 1)..];
                        var m = Regex.Match(hp, @"^(.*?):(\d+)$");
                        Add(fields, "Host", m.Success ? m.Groups[1].Value : hp);
                        if (m.Success) Add(fields, "Port", m.Groups[2].Value);
                    }
                    else Add(fields, "Adres", first);
                    for (var i = 1; i < uris.Count; i++) Add(fields, $"Adres {i + 1}", uris[i]);
                }
                Add(fields, "Doğrulama", Otp(Str(login, "totp"), name), true);
                break;
            }
            case 2: // secure note
                kind = "NOT";
                break;
            case 3: // card
            {
                kind = "NOT";
                var c = it.GetProperty("card");
                Add(fields, "Kart sahibi", Str(c, "cardholderName"));
                Add(fields, "Kart markası", Str(c, "brand"));
                Add(fields, "Kart no", Str(c, "number"), true);
                var mm = Str(c, "expMonth"); var yy = Str(c, "expYear");
                Add(fields, "Son kullanma", mm.Length + yy.Length > 0 ? $"{mm.PadLeft(2, '0')}/{yy}" : "");
                Add(fields, "Güvenlik kodu", Str(c, "code"), true);
                break;
            }
            case 4: // identity
            {
                kind = "NOT";
                var i = it.GetProperty("identity");
                var full = string.Join(' ', new[] { "title", "firstName", "middleName", "lastName" }.Select(k => Str(i, k)).Where(s => s.Length > 0));
                Add(fields, "Ad soyad", full);
                Add(fields, "Kullanıcı", Str(i, "username"));
                Add(fields, "E-posta", Str(i, "email"));
                Add(fields, "Telefon", Str(i, "phone"));
                Add(fields, "Şirket", Str(i, "company"));
                var addr = string.Join(", ", new[] { "address1", "address2", "address3", "postalCode", "city", "state", "country" }.Select(k => Str(i, k)).Where(s => s.Length > 0));
                Add(fields, "Adres bilgisi", addr);
                Add(fields, "Kimlik no", Str(i, "ssn"), true);
                Add(fields, "Pasaport no", Str(i, "passportNumber"), true);
                Add(fields, "Ehliyet no", Str(i, "licenseNumber"), true);
                break;
            }
            case 5: // ssh key
            {
                kind = "SSH";
                var k = it.GetProperty("sshKey");
                Add(fields, "Özel anahtar", Str(k, "privateKey"), true);
                Add(fields, "Açık anahtar", Str(k, "publicKey"));
                Add(fields, "Parmak izi", Str(k, "keyFingerprint"));
                break;
            }
            default:
                return null;
        }

        if (it.TryGetProperty("fields", out var custom) && custom.ValueKind == JsonValueKind.Array)
            foreach (var cf in custom.EnumerateArray())
            {
                var type = cf.TryGetProperty("type", out var ct) && ct.TryGetInt32(out var cti) ? cti : 0;
                if (type == 3) continue; // linked field: points at another field, no value of its own
                var label = Str(cf, "name");
                if (label.Length == 0) label = "Alan";
                while (fields.Any(x => x.Key.Equals(label, StringComparison.OrdinalIgnoreCase))) label += " (2)";
                Add(fields, label, Str(cf, "value"), type == 1);
            }

        return new EntryIn(null, "", kind, name, null, fav, null, fields, notes);
    }

    private static string GuessKind(string name, string? uri)
    {
        var scheme = uri?.Split("://", 2) is { Length: 2 } p ? p[0].ToUpperInvariant() : "";
        if (scheme is "RDP" or "SSH") return scheme;
        var words = WordSplit().Split(name.ToUpperInvariant()).ToHashSet();
        if (words.Contains("RDP")) return "RDP";
        if (words.Contains("SSH")) return "SSH";
        if (words.Contains("VPN")) return "VPN";
        if (words.Overlaps(["DB", "SQL", "MSSQL", "POSTGRES", "POSTGRESQL", "PG", "MYSQL", "ORACLE", "DATABASE"])) return "DB";
        return "USER";
    }

    /// <summary>Bitwarden keeps either an otpauth URI or a bare secret; KeePassXC wants the URI.</summary>
    private static string Otp(string totp, string name)
    {
        totp = totp.Trim();
        if (totp.Length == 0 || totp.Contains("://")) return totp;
        return $"otpauth://totp/{Uri.EscapeDataString(name)}?secret={totp.Replace(" ", "").ToUpperInvariant()}&period=30&digits=6";
    }

    private static void Add(List<FieldIn> fields, string key, string value, bool secret = false)
    {
        if (!string.IsNullOrEmpty(value)) fields.Add(new FieldIn(key, value, secret));
    }

    private static Dictionary<string, string> Names(JsonElement root, string prop)
    {
        var d = new Dictionary<string, string>();
        if (root.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var x in arr.EnumerateArray()) d[Str(x, "id")] = Str(x, "name");
        return d;
    }

    private static string Str(JsonElement e, string prop) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => ""
            }
            : "";

    private static DateTime? Date(JsonElement e, string prop) =>
        DateTime.TryParse(Str(e, prop), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    [GeneratedRegex("[^A-Z0-9ÇĞİÖŞÜ]+")]
    private static partial Regex WordSplit();
}
