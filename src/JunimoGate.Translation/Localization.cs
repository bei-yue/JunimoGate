using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using JunimoGate.Mods;

namespace JunimoGate.Translation;

public enum TranslationMode { Missing, Changed, All }

public sealed record TranslationRow(string File, string Key, string Source, string? Existing)
{
    public const string Default = "i18n/default.json";
    public const string Display = "manifest.json";
    public string Id => File + "/" + Key;
    public string Hash { get; } = Digest(Source);
    public bool Covered => Existing != null && Tokens.Valid(Source, Existing) &&
        (Tokens.Chinese(Existing) || Existing != Source && !Source.Any(char.IsAsciiLetter));
    public static string Digest(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}

public sealed record TranslationMemory(string SourceHash, string ContextHash, string Text, bool Manual,
    string Model, DateTimeOffset Updated);
public sealed record TranslationDraft(string SourceHash, string ContextHash, string Text, bool Manual, bool Skip = false,
    string? Original = null, string? TaskId = null);
public interface ITranslationStore
{
    Dictionary<string, TranslationMemory> ReadMemory(string uniqueId);
    Dictionary<string, TranslationDraft> ReadDrafts(string libraryId);
    void Save(string uniqueId, string libraryId, string id, TranslationDraft draft, TranslationMemory? memory);
    void DeleteDraft(string libraryId, string id);
    void ClearDrafts(string libraryId);
}

public static class Tokens
{
    private static readonly Regex Protected = new(
        @"\{\{[^{}]*\}\}|\{[^{}]*\}|#\$[^#\r\n]*#|\$[a-zA-Z0-9]+|@|\\[nrt]|\r\n|[\r\n\t]|\([A-Za-z]+\)[a-zA-Z0-9_\-]+(?:\.[a-zA-Z0-9_\-]+)*|%\d*\$?[sdif]|</?[a-zA-Z][^<>\r\n]*>|\[\d+\]|\^|#",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Marker = new(@"⟦(\d+)⟧", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    public static bool Chinese(string s) => s.Any(c => c is >= '\u3400' and <= '\u9fff');
    public static bool Useful(string text)
    {
        var plain = Protected.Replace(text, "");
        return plain.Any(char.IsLetter) && (!Chinese(plain) || plain.Any(char.IsAsciiLetter));
    }
    public static bool Valid(string source, string answer) =>
        !string.IsNullOrWhiteSpace(answer) && answer.Length <= 32768 && !answer.Contains('\0') &&
        !answer.Contains('⟦') && !answer.Contains('⟧') &&
        Protected.Matches(source).Select(m => m.Value).SequenceEqual(Protected.Matches(answer).Select(m => m.Value));

    public static string Mask(string source)
    {
        if (source.Contains('⟦') || source.Contains('⟧')) throw new InvalidDataException("Reserved marker.");
        int n = 0;
        return Protected.Replace(source, _ => $"⟦{n++}⟧");
    }

    public static string? Restore(string source, string answer)
    {
        if (answer.Length > 32768) return null;
        var tokens = Protected.Matches(source);
        int next = 0;
        foreach (Match tag in Marker.Matches(answer))
            if (tag.Value != $"⟦{next++}⟧") return null;
        if (next != tokens.Count) return null;
        int i = 0;
        var text = Marker.Replace(answer, _ => tokens[i++].Value);
        return Valid(source, text) && (Chinese(text) || !source.Any(char.IsAsciiLetter)) ? text : null;
    }
}

public sealed class TranslationDocument
{
    public ModLibraryItem Mod { get; }
    public IReadOnlyList<TranslationRow> Rows { get; }
    public int Covered => Rows.Count(x => x.Covered);
    public int I18nCount => Rows.Count(x => x.File == TranslationRow.Default);
    private readonly Dictionary<string, JsonElement> existing;
    private readonly string? baseline, locale;
    private readonly string root;
    public const string Output = "i18n/zh.json";
    public const int Limit = 4 * 1024 * 1024;

    private static string? ReadFile(string root, string name)
    {
        var directory = Path.Combine(root, "i18n");
        var path = Path.Combine(root, name);
        foreach (var part in new[] { root, directory, path })
        {
            if ((File.Exists(part) || Directory.Exists(part)) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Links are not accepted.");
        }
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > Limit) throw new InvalidDataException("Locale too large.");
        return File.ReadAllText(path, new UTF8Encoding(false, true));
    }

    private static Dictionary<string, JsonElement> Parse(string? json)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (json == null) return result;
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid locale.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Name.Length is 0 or > 1024 || prop.Name.Contains('\0') || !seen.Add(prop.Name) || result.Count >= 30000)
                throw new InvalidDataException("Ambiguous locale keys.");
            result[prop.Name] = prop.Value.Clone();
        }
        return result;
    }

    public TranslationDocument(ModLibraryRepository library, ModLibraryItem mod, string? title = null, string? description = null)
    {
        mod.Validate();
        Mod = mod;
        root = library.Layout.GetItemFilesDirectory(mod.LibraryItemId);
        baseline = ReadFile(root, TranslationRow.Default);
        locale = ReadFile(root, Output);
        existing = Parse(locale);
        var values = new List<TranslationRow>();
        var aliases = existing.Keys.ToDictionary(k => k, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, raw) in Parse(baseline))
        {
            if (raw.ValueKind != JsonValueKind.String || raw.GetString() is not { } source ||
                string.IsNullOrWhiteSpace(source) || !Tokens.Useful(source)) continue;
            if (aliases.TryGetValue(key, out var actual) && actual != key)
                throw new InvalidDataException("Locale capitalization conflict.");
            if (existing.TryGetValue(key, out var old) && old.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                continue;
            values.Add(new(TranslationRow.Default, key, source, old.ValueKind == JsonValueKind.String ? old.GetString() : null));
        }
        if (Tokens.Useful(mod.Manifest.Name)) values.Add(new(TranslationRow.Display, "Name", mod.Manifest.Name, title));
        if (mod.Manifest.Description is { Length: > 0 } desc && Tokens.Useful(desc))
            values.Add(new(TranslationRow.Display, "Description", desc, description));
        Rows = values;
    }

    public void CheckUnchanged()
    {
        if (ReadFile(root, TranslationRow.Default) != baseline || ReadFile(root, Output) != locale)
            throw new InvalidOperationException("The Mod changed during preview.");
    }

    public byte[] MakeArchive(IReadOnlyDictionary<string, TranslationDraft> drafts)
    {
        CheckUnchanged();
        var values = new Dictionary<string, JsonElement>(existing);
        foreach (var row in Rows.Where(x => x.File == TranslationRow.Default))
        {
            if (!drafts.TryGetValue(row.Id, out var d) || d.Skip) continue;
            if (row.Hash != d.SourceHash || row.Existing != d.Original || !Tokens.Valid(row.Source, d.Text)) throw new InvalidDataException("Invalid translation.");
            values[row.Key] = JsonSerializer.SerializeToElement(d.Text);
        }
        if (values.Count == 0) throw new InvalidDataException("No translations.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(values, new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        if (bytes.Length > Limit) throw new InvalidDataException("Translation exceeds limit.");
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            using var entry = zip.CreateEntry(Output, CompressionLevel.NoCompression).Open();
            entry.Write(bytes);
        }
        return output.ToArray();
    }

    // The Android caller owns the game-launch lease, including the pending-selection check.
    public async Task InstallAsync(ModLibraryRepository library, IReadOnlyDictionary<string, TranslationDraft> drafts,
        CancellationToken token)
    {
        var target = ModTranslationTarget.FromLibraryItem(Mod);
        using var stream = new MemoryStream(MakeArchive(drafts));
        await using var tx = library.CreateTranslationTransaction([target], "JunimoGate-AI-zh.zip");
        await tx.ScanAsync(stream, token);
        if (tx.ScanResult is not { CanCommit: true, Files.Count: 1 } plan ||
            plan.Files[0].TargetPath != Output || plan.Files[0].LibraryItemId != Mod.LibraryItemId)
            throw new InvalidDataException("Unsafe patch mapping.");
        CheckUnchanged();
        await tx.CommitAsync(token);
    }
}
