/*
 * Vault: the open .kdbx file and everything the UI does with it. Storage is plain KeePass (KDBX 4,
 * Argon2id) through KeePassLib, so the same file opens in KeePassXC / KeePassDX.
 *
 * Layout inside the file:
 *   root "Erebor"
 *     <project group>  -> entries (sub-groups of a project are flattened into it)
 *     "Çöp kutusu"     -> KeePass recycle bin
 * Per entry: Title/UserName/Password/URL/Notes standard fields, other fields as custom strings,
 * kind (RDP/SSH/DB/VPN/USER/NOT) and environment in CustomData, favourite as the tag "Favori".
 */
using System.IO;
using System.Security.Cryptography;
using System.Text;
using KeePassLib;
using KeePassLib.Collections;
using KeePassLib.Cryptography.KeyDerivation;
using KeePassLib.Interfaces;
using KeePassLib.Keys;
using KeePassLib.Security;
using KeePassLib.Serialization;

namespace Erebor;

public sealed class UserError(string message) : Exception(message);

public sealed record FieldDto(string Key, string? Value, bool Secret);
public sealed record EntryDto(string Id, string Project, string Type, string Title, string Sub, string? Env, bool Fav,
    string[] Tags, bool HasPassword, bool HasOtp, List<FieldDto> Fields, string Notes, string Modified, bool Trashed);
public sealed record ProjectDto(string Id, string Name, int Count);
public sealed record FieldIn(string Key, string? Value, bool Secret);
public sealed record EntryIn(string? Id, string Project, string Type, string Title, string? Env, bool Fav,
    string[]? Tags, List<FieldIn> Fields, string? Notes);

public sealed class Vault
{
    public const string TrashName = "Çöp kutusu";
    public const string DefaultProject = "Genel";
    private const string FavTag = "Favori";
    private const string KindKey = "Kasa.Tip";
    private const string EnvKey = "Kasa.Ortam";
    private const string SourceKey = "Kasa.Kaynak";

    public static readonly string[] Kinds = ["VPN", "RDP", "SSH", "DB", "USER", "NOT"];

    // UI label <-> KeePass field name
    private static readonly Dictionary<string, string> LabelToKey = new()
    {
        ["Kullanıcı"] = PwDefs.UserNameField,
        ["Parola"] = PwDefs.PasswordField,
        ["Adres"] = PwDefs.UrlField,
        ["Doğrulama"] = "otp",
    };
    private static readonly Dictionary<string, string> KeyToLabel = LabelToKey.ToDictionary(p => p.Value, p => p.Key);

    private readonly object _gate = new();
    private PwDatabase? _db;

    public string? Path { get; private set; }
    public bool IsOpen => _db is { IsOpen: true };

    // ------------------------------------------------------------------ open / create / close

    public void Create(string path, string password)
    {
        if (password.Length < 8) throw new UserError("Ana parola en az 8 karakter olmalı.");
        if (File.Exists(path)) throw new UserError("Bu konumda zaten bir dosya var: " + path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        lock (_gate)
        {
            var db = new PwDatabase();
            db.New(IOConnectionInfo.FromPath(path), Key(password));
            db.Name = "Erebor";
            db.RootGroup.Name = "Erebor";
            var kdf = new Argon2Kdf(Argon2Type.ID).GetDefaultParameters();
            kdf.SetUInt64(Argon2Kdf.ParamMemory, 64UL * 1024 * 1024);
            kdf.SetUInt64(Argon2Kdf.ParamIterations, 16);
            kdf.SetUInt32(Argon2Kdf.ParamParallelism, 2);
            db.KdfParameters = kdf;
            db.RecycleBinEnabled = true;
            db.RootGroup.AddGroup(new PwGroup(true, true, DefaultProject, PwIcon.Folder), true);
            db.Save(new NullStatusLogger());
            _db = db;
            Path = path;
        }
    }

    public void Open(string path, string password)
    {
        if (!File.Exists(path)) throw new UserError("Kasa dosyası bulunamadı: " + path);
        lock (_gate)
        {
            Close();
            var db = new PwDatabase();
            try { db.Open(IOConnectionInfo.FromPath(path), Key(password), new NullStatusLogger()); }
            catch (InvalidCompositeKeyException) { throw new UserError("Ana parola yanlış."); }
            _db = db;
            Path = path;
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            if (_db is { IsOpen: true }) _db.Close();
            _db = null;
        }
    }

    private static CompositeKey Key(string password)
    {
        var k = new CompositeKey();
        k.AddUserKey(new KcpPassword(password));
        return k;
    }

    private PwDatabase Db => _db is { IsOpen: true } db ? db : throw new UserError("Kasa kilitli.");

    // ------------------------------------------------------------------ read

    public object Snapshot()
    {
        lock (_gate)
        {
            var db = Db;
            var trash = TrashGroup(db, false);
            var projects = new List<ProjectDto>();
            var entries = new List<EntryDto>();
            if (db.RootGroup.Entries.UCount > 0)
            {
                // entries sitting directly in the root (files made elsewhere)
                foreach (var pe in db.RootGroup.Entries) entries.Add(ToDto(pe, db.RootGroup, false));
                projects.Add(new ProjectDto(db.RootGroup.Uuid.ToHexString(), db.RootGroup.Name, (int)db.RootGroup.Entries.UCount));
            }
            foreach (var g in db.RootGroup.Groups)
            {
                if (trash != null && g.Uuid.Equals(trash.Uuid)) continue;
                var list = g.GetEntries(true);
                projects.Add(new ProjectDto(g.Uuid.ToHexString(), g.Name, (int)list.UCount));
                foreach (var pe in list) entries.Add(ToDto(pe, g, false));
            }
            if (trash != null)
                foreach (var pe in trash.GetEntries(true)) entries.Add(ToDto(pe, ProjectOf(db, pe) ?? trash, true));
            projects.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            return new { projects, entries, file = Path };
        }
    }

    /// <summary>Entry with every value in clear text, for the editor.</summary>
    public EntryDto Full(string id)
    {
        lock (_gate)
        {
            var db = Db;
            var pe = Find(db, id);
            var dto = ToDto(pe, ProjectOf(db, pe) ?? db.RootGroup, IsInTrash(db, pe));
            var fields = dto.Fields.Select(f => f with { Value = Read(pe, f.Key) }).ToList();
            return dto with { Fields = fields };
        }
    }

    public string Read(string id, string label)
    {
        lock (_gate) return Read(Find(Db, id), label);
    }

    private static string Read(PwEntry pe, string label) => pe.Strings.ReadSafe(StoreKey(label));

    public (string kind, Dictionary<string, string> values) ReadAll(string id)
    {
        lock (_gate)
        {
            var pe = Find(Db, id);
            var values = new Dictionary<string, string>();
            foreach (var kv in pe.Strings) values[Label(kv.Key)] = kv.Value.ReadString();
            return (KindOf(pe), values);
        }
    }

    private EntryDto ToDto(PwEntry pe, PwGroup project, bool trashed)
    {
        var fields = new List<FieldDto>();
        foreach (var kv in pe.Strings)
        {
            if (kv.Key is PwDefs.TitleField or PwDefs.NotesField) continue;
            if (kv.Value.IsEmpty) continue;
            var secret = kv.Value.IsProtected || kv.Key is PwDefs.PasswordField or "otp";
            fields.Add(new FieldDto(Label(kv.Key), secret ? null : kv.Value.ReadString(), secret));
        }
        string Plain(string label) => fields.FirstOrDefault(f => f.Key == label && !f.Secret)?.Value ?? "";
        var notes = pe.Strings.ReadSafe(PwDefs.NotesField);
        var sub = new[] { Plain("Alias"), Plain("Host"), Plain("Kullanıcı"), Plain("İstemci"), Plain("Adres") }
                      .FirstOrDefault(s => s.Length > 0)
                  ?? notes.Split('\n')[0].Trim();
        var tags = pe.Tags.Where(t => !t.Equals(FavTag, StringComparison.OrdinalIgnoreCase)).ToArray();
        var env = pe.CustomData.Get(EnvKey);
        return new EntryDto(
            pe.Uuid.ToHexString(), project.Uuid.ToHexString(), KindOf(pe),
            pe.Strings.ReadSafe(PwDefs.TitleField), sub, string.IsNullOrEmpty(env) ? null : env,
            pe.HasTag(FavTag), tags,
            !pe.Strings.GetSafe(PwDefs.PasswordField).IsEmpty, !pe.Strings.GetSafe("otp").IsEmpty,
            fields, notes, pe.LastModificationTime.ToLocalTime().ToString("dd.MM.yyyy HH:mm"), trashed);
    }

    private static string KindOf(PwEntry pe)
    {
        var k = pe.CustomData.Get(KindKey);
        if (!string.IsNullOrEmpty(k) && Kinds.Contains(k)) return k;
        // file made elsewhere: anything with credentials is an account, the rest a note
        return pe.Strings.GetSafe(PwDefs.PasswordField).IsEmpty && pe.Strings.GetSafe(PwDefs.UserNameField).IsEmpty ? "NOT" : "USER";
    }

    private static string Label(string key) => KeyToLabel.TryGetValue(key, out var l) ? l : key;
    private static string StoreKey(string label) => LabelToKey.TryGetValue(label, out var k) ? k : label;

    // ------------------------------------------------------------------ write

    public string SaveEntry(EntryIn input)
    {
        if (string.IsNullOrWhiteSpace(input.Title)) throw new UserError("Başlık boş olamaz.");
        if (!Kinds.Contains(input.Type)) throw new UserError("Bilinmeyen tür: " + input.Type);
        lock (_gate)
        {
            var db = Db;
            var project = FindGroup(db, input.Project);
            PwEntry pe;
            if (string.IsNullOrEmpty(input.Id))
            {
                pe = new PwEntry(true, true);
                project.AddEntry(pe, true);
            }
            else
            {
                pe = Find(db, input.Id);
                pe.CreateBackup(db);
                if (ProjectOf(db, pe) is { } current && !current.Uuid.Equals(project.Uuid))
                    Move(pe, project);
            }
            Apply(db, pe, input);
            pe.Touch(true);
            pe.MaintainBackups(db);
            Persist();
            return pe.Uuid.ToHexString();
        }
    }

    private void Apply(PwDatabase db, PwEntry pe, EntryIn input)
    {
        var keep = new HashSet<string>();
        pe.Strings.Set(PwDefs.TitleField, new ProtectedString(db.MemoryProtection.ProtectTitle, input.Title.Trim()));
        pe.Strings.Set(PwDefs.NotesField, new ProtectedString(false, (input.Notes ?? "").Replace("\r\n", "\n")));
        keep.Add(PwDefs.TitleField);
        keep.Add(PwDefs.NotesField);
        foreach (var f in input.Fields)
        {
            var label = (f.Key ?? "").Trim();
            if (label.Length == 0 || label.StartsWith("Kasa.")) continue;
            var key = StoreKey(label);
            if (key is PwDefs.TitleField or PwDefs.NotesField) continue;
            var value = f.Value ?? "";
            if (value.Length == 0) continue;
            var secret = f.Secret || key is PwDefs.PasswordField or "otp";
            pe.Strings.Set(key, new ProtectedString(secret, value));
            keep.Add(key);
        }
        foreach (var k in pe.Strings.GetKeys().Where(k => !keep.Contains(k)).ToList()) pe.Strings.Remove(k);

        pe.CustomData.Set(KindKey, input.Type);
        if (string.IsNullOrEmpty(input.Env)) pe.CustomData.Remove(EnvKey); else pe.CustomData.Set(EnvKey, input.Env);

        var tags = (input.Tags ?? []).Select(t => t.Trim()).Where(t => t.Length > 0 && !t.Equals(FavTag, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        if (input.Fav) tags.Insert(0, FavTag);
        pe.Tags.Clear();
        foreach (var t in tags) pe.AddTag(t);
    }

    public void SetFav(string id, bool fav)
    {
        lock (_gate)
        {
            var pe = Find(Db, id);
            if (fav) pe.AddTag(FavTag); else pe.RemoveTag(FavTag);
            pe.Touch(true);
            Persist();
        }
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            var db = Db;
            var pe = Find(db, id);
            if (IsInTrash(db, pe))
            {
                pe.ParentGroup.Entries.Remove(pe);
                db.DeletedObjects.Add(new PwDeletedObject(pe.Uuid, DateTime.UtcNow));
            }
            else
            {
                Move(pe, TrashGroup(db, true)!);
            }
            Persist();
        }
    }

    /// <summary>Moves entries (also out of the trash) into a project or into the trash; one write.</summary>
    public int MoveEntries(IEnumerable<string> ids, string? projectId, bool toTrash)
    {
        lock (_gate)
        {
            var db = Db;
            var target = toTrash ? TrashGroup(db, true)! : FindGroup(db, projectId ?? "");
            var moved = 0;
            foreach (var id in ids.Distinct())
            {
                var pe = Find(db, id);
                if (toTrash ? IsInTrash(db, pe) : !IsInTrash(db, pe) && ProjectOf(db, pe) == target) continue;
                Move(pe, target);
                moved++;
            }
            if (moved > 0) Persist();
            return moved;
        }
    }

    public void Restore(string id)
    {
        lock (_gate)
        {
            var db = Db;
            var pe = Find(db, id);
            var target = db.RootGroup.FindGroup(pe.PreviousParentGroup, true);
            if (target == null || IsTrash(db, target)) target = db.RootGroup.FindCreateGroup(DefaultProject, true);
            Move(pe, target);
            Persist();
        }
    }

    public void EmptyTrash()
    {
        lock (_gate)
        {
            var db = Db;
            var trash = TrashGroup(db, false);
            if (trash == null) return;
            foreach (var pe in trash.GetEntries(true).ToList())
            {
                pe.ParentGroup.Entries.Remove(pe);
                db.DeletedObjects.Add(new PwDeletedObject(pe.Uuid, DateTime.UtcNow));
            }
            Persist();
        }
    }

    public string SaveProject(string? id, string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new UserError("Proje adı boş olamaz.");
        if (name.Equals(TrashName, StringComparison.CurrentCultureIgnoreCase)) throw new UserError("Bu ad ayrılmış.");
        lock (_gate)
        {
            var db = Db;
            var clash = db.RootGroup.Groups.FirstOrDefault(g => g.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
            PwGroup g;
            if (string.IsNullOrEmpty(id))
            {
                if (clash != null) throw new UserError("Bu adla bir proje zaten var.");
                g = new PwGroup(true, true, name, PwIcon.Folder);
                db.RootGroup.AddGroup(g, true);
            }
            else
            {
                g = FindGroup(db, id);
                if (clash != null && !clash.Uuid.Equals(g.Uuid)) throw new UserError("Bu adla bir proje zaten var.");
                g.Name = name;
                g.Touch(true);
            }
            Persist();
            return g.Uuid.ToHexString();
        }
    }

    public void DeleteProject(string id)
    {
        lock (_gate)
        {
            var db = Db;
            var g = FindGroup(db, id);
            if (g == db.RootGroup || IsTrash(db, g)) throw new UserError("Bu grup silinemez.");
            if (g.GetEntriesCount(true) > 0) throw new UserError("Projede kayıt var. Önce kayıtları taşı ya da sil.");
            g.ParentGroup.Groups.Remove(g);
            db.DeletedObjects.Add(new PwDeletedObject(g.Uuid, DateTime.UtcNow));
            Persist();
        }
    }

    // ------------------------------------------------------------------ import support

    public PwGroup ProjectByName(string name)
    {
        var db = Db;
        name = string.IsNullOrWhiteSpace(name) ? DefaultProject : name.Trim();
        return db.RootGroup.Groups.FirstOrDefault(g => g.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))
               ?? db.RootGroup.FindCreateGroup(name, true);
    }

    public bool HasSource(string source)
    {
        foreach (var pe in Db.RootGroup.GetEntries(true))
            if (pe.CustomData.Get(SourceKey) == source) return true;
        return false;
    }

    /// <summary>Adds one imported entry; history holds older passwords (oldest first).</summary>
    public void AddImported(string project, EntryIn input, string source, DateTime? created, DateTime? modified,
        IEnumerable<(string password, DateTime when)> history)
    {
        var db = Db;
        var g = ProjectByName(project);
        var pe = new PwEntry(true, true);
        g.AddEntry(pe, true);
        Apply(db, pe, input);
        pe.CustomData.Set(SourceKey, source);
        foreach (var (old, when) in history)
        {
            var h = pe.CloneDeep();
            h.History = new PwObjectList<PwEntry>();
            h.Strings.Set(PwDefs.PasswordField, new ProtectedString(true, old));
            h.LastModificationTime = when.ToUniversalTime();
            pe.History.Add(h);
        }
        if (created is { } c) pe.CreationTime = c.ToUniversalTime();
        if (modified is { } m) pe.LastModificationTime = m.ToUniversalTime();
    }

    /// <summary>Copies the vault file as it is on disk (every change is already saved) and checks the copy.</summary>
    public void CopyTo(string dest)
    {
        lock (_gate)
        {
            _ = Db;
            if (Path == null || !File.Exists(Path)) throw new UserError("Kasa dosyası bulunamadı.");
            if (string.Equals(System.IO.Path.GetFullPath(dest), System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase))
                throw new UserError("Yedek, kasa dosyasının kendisi olamaz.");
            File.Copy(Path, dest, true);
            if (!SHA256.HashData(File.ReadAllBytes(Path)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(dest))))
                throw new UserError("Yedek yazıldı ama asıl dosyayla aynı değil. Başka bir yere dene.");
        }
    }

    /// <summary>Runs several import calls under the vault lock and writes the file once.</summary>
    public void Batch(Action body)
    {
        lock (_gate)
        {
            _ = Db;
            body();
            Persist();
        }
    }

    // ------------------------------------------------------------------ helpers

    private void Persist()
    {
        var db = Db;
        // keep the previous version next to the file before every write
        if (Path != null && File.Exists(Path)) File.Copy(Path, Path + ".yedek", true);
        db.Save(new NullStatusLogger());
    }

    private static PwEntry Find(PwDatabase db, string id) =>
        db.RootGroup.FindEntry(Uuid(id), true) ?? throw new UserError("Kayıt bulunamadı.");

    private static PwGroup FindGroup(PwDatabase db, string id)
    {
        var u = Uuid(id);
        if (db.RootGroup.Uuid.Equals(u)) return db.RootGroup;
        return db.RootGroup.FindGroup(u, true) ?? throw new UserError("Proje bulunamadı.");
    }

    private static PwUuid Uuid(string hex)
    {
        try { return new PwUuid(Convert.FromHexString(hex)); }
        catch { throw new UserError("Geçersiz kimlik."); }
    }

    /// <summary>Top-level group an entry belongs to (its project), or null for the root.</summary>
    private static PwGroup? ProjectOf(PwDatabase db, PwEntry pe)
    {
        var g = pe.ParentGroup;
        if (g == null || g == db.RootGroup) return g;
        while (g.ParentGroup != null && g.ParentGroup != db.RootGroup) g = g.ParentGroup;
        if (IsTrash(db, g))
        {
            // in the trash: report where it came from
            var prev = db.RootGroup.FindGroup(pe.PreviousParentGroup, true);
            return prev != null && !IsTrash(db, prev) ? prev : null;
        }
        return g;
    }

    private static void Move(PwEntry pe, PwGroup target)
    {
        var from = pe.ParentGroup;
        from.Entries.Remove(pe);
        target.AddEntry(pe, true, true);
        pe.PreviousParentGroup = from.Uuid;
        pe.LocationChanged = DateTime.UtcNow;
    }

    private static bool IsTrash(PwDatabase db, PwGroup g) =>
        db.RecycleBinEnabled && !db.RecycleBinUuid.Equals(PwUuid.Zero) && g.Uuid.Equals(db.RecycleBinUuid);

    private static bool IsInTrash(PwDatabase db, PwEntry pe)
    {
        for (var g = pe.ParentGroup; g != null; g = g.ParentGroup)
            if (IsTrash(db, g)) return true;
        return false;
    }

    private static PwGroup? TrashGroup(PwDatabase db, bool create)
    {
        if (!db.RecycleBinUuid.Equals(PwUuid.Zero) && db.RootGroup.FindGroup(db.RecycleBinUuid, true) is { } g) return g;
        if (!create) return null;
        g = new PwGroup(true, true, TrashName, PwIcon.TrashBin) { EnableAutoType = false, EnableSearching = false };
        db.RootGroup.AddGroup(g, true);
        db.RecycleBinEnabled = true;
        db.RecycleBinUuid = g.Uuid;
        db.RecycleBinChanged = DateTime.UtcNow;
        return g;
    }

    // ------------------------------------------------------------------ password generator / TOTP

    public static string Generate(int length, bool upper, bool lower, bool digits, bool symbols)
    {
        length = Math.Clamp(length, 6, 128);
        var sets = new List<string>();
        if (upper) sets.Add("ABCDEFGHJKLMNPQRSTUVWXYZ");
        if (lower) sets.Add("abcdefghijkmnopqrstuvwxyz");
        if (digits) sets.Add("23456789");
        if (symbols) sets.Add("!@#$%^&*-_=+?.,;:");
        if (sets.Count == 0) sets.Add("abcdefghijkmnopqrstuvwxyz");
        var all = string.Concat(sets);
        var chars = new char[length];
        // one from each chosen set, the rest from all, then shuffle
        for (var i = 0; i < length; i++)
            chars[i] = i < sets.Count ? sets[i][RandomNumberGenerator.GetInt32(sets[i].Length)] : all[RandomNumberGenerator.GetInt32(all.Length)];
        for (var i = length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }

    /// <summary>Current code for an otpauth:// URI or a bare base32 secret.</summary>
    public static (string code, int remaining)? Totp(string otp)
    {
        if (string.IsNullOrWhiteSpace(otp)) return null;
        string secret = otp.Trim();
        int digits = 6, period = 30;
        var algo = "SHA1";
        if (secret.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
        {
            var q = new Uri(secret).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0].ToLowerInvariant(), p => Uri.UnescapeDataString(p[1]));
            secret = q.GetValueOrDefault("secret", "");
            if (q.TryGetValue("digits", out var d) && int.TryParse(d, out var dd)) digits = dd;
            if (q.TryGetValue("period", out var p) && int.TryParse(p, out var pp) && pp > 0) period = pp;
            if (q.TryGetValue("algorithm", out var a)) algo = a.ToUpperInvariant();
        }
        var key = Base32(secret);
        if (key.Length == 0) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var counter = BitConverter.GetBytes(now / period);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        byte[] hash = algo switch
        {
            "SHA256" => HMACSHA256.HashData(key, counter),
            "SHA512" => HMACSHA512.HashData(key, counter),
            _ => HMACSHA1.HashData(key, counter),
        };
        var o = hash[^1] & 0x0F;
        var bin = ((hash[o] & 0x7F) << 24) | (hash[o + 1] << 16) | (hash[o + 2] << 8) | hash[o + 3];
        var code = (bin % (int)Math.Pow(10, digits)).ToString().PadLeft(digits, '0');
        return (code, period - (int)(now % period));
    }

    private static byte[] Base32(string s)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var clean = new StringBuilder();
        foreach (var ch in s.ToUpperInvariant()) if (alphabet.Contains(ch)) clean.Append(ch);
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var ch in clean.ToString())
        {
            buffer = (buffer << 5) | alphabet.IndexOf(ch);
            bits += 5;
            if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return bytes.ToArray();
    }
}
