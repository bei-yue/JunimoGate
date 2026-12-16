using Android.Content;
using Android.Database.Sqlite;
using JunimoGate.Translation;
using System.Text.Json;

namespace JunimoGate.Android;

internal sealed record AiAccount(TranslationOptions Options, string Key);
internal sealed record AiQueue(string[] Ids, TranslationMode Mode, int Index, string Status, string TaskId);
internal sealed record AiDisplay(string? Name, string? Description);

internal sealed class TranslationStorage : ITranslationStore, IDisposable
{
    internal const string Alias = "JunimoGate.Translation.v1";
    private readonly SQLiteDatabase db;
    public TranslationStorage(Context context)
    {
        db = SQLiteDatabase.OpenOrCreateDatabase(Path.Combine(context.NoBackupFilesDir!.AbsolutePath,
            "translation-v1.db"), null)!;
        db.ExecSQL("CREATE TABLE IF NOT EXISTS translations (scope TEXT, id TEXT, data TEXT NOT NULL, PRIMARY KEY(scope,id))");
    }
    public void Dispose()
    {
        db.Close();
        db.Dispose();
    }
    public static ISharedPreferences Prefs(Context c) => c.GetSharedPreferences("private-translation", FileCreationMode.Private)!;
    public static AiDisplay Display(ISharedPreferences prefs, string id)
    {
        var saved = prefs.GetString("display-" + id, null);
        return saved == null ? new(null, null) : JsonSerializer.Deserialize<AiDisplay>(saved) ?? new(null, null);
    }

    private Dictionary<string, T> Read<T>(string scope) where T : class
    {
        var result = new Dictionary<string, T>();
        using var rows = db.RawQuery("SELECT id,data FROM translations WHERE scope=?", [scope])!;
        while (rows.MoveToNext())
            if (JsonSerializer.Deserialize<T>(rows.GetString(1)!) is { } item) result[rows.GetString(0)!] = item;
        return result;
    }
    private void Put<T>(string scope, string id, T record)
    {
        using var write = db.CompileStatement("INSERT OR REPLACE INTO translations(scope,id,data) VALUES (?,?,?)")!;
        write.BindString(1, scope);
        write.BindString(2, id);
        write.BindString(3, JsonSerializer.Serialize(record));
        write.Execute();
    }
    public Dictionary<string, TranslationMemory> ReadMemory(string uniqueId) => Read<TranslationMemory>("zh:" + uniqueId);
    public Dictionary<string, TranslationDraft> ReadDrafts(string libraryId) => Read<TranslationDraft>("draft:" + libraryId);
    public void Save(string uniqueId, string libraryId, string id, TranslationDraft draft, TranslationMemory? memory)
    {
        db.BeginTransaction();
        try
        {
            Put("draft:" + libraryId, id, draft);
            if (memory != null) Put("zh:" + uniqueId, id, memory);
            db.SetTransactionSuccessful();
        }
        finally { db.EndTransaction(); }
    }
    public void DeleteDraft(string libraryId, string id) =>
        db.Delete("translations", "scope=? AND id=?", ["draft:" + libraryId, id]);
    public void ClearDrafts(string libraryId) => db.Delete("translations", "scope=?", ["draft:" + libraryId]);
}
