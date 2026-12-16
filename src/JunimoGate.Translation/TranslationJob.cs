using System.Net;
using System.Text.Json;

namespace JunimoGate.Translation;

public sealed record JobProgress(int Done, int Total, int Failed);

public sealed class TranslationJob
{
    private readonly TranslationDocument doc;
    private readonly TranslationOptions options;
    private readonly ITranslationStore store;
    private readonly Dictionary<string, TranslationMemory> cache;
    private readonly Dictionary<string, string> terms;
    private readonly string context;
    private readonly string? taskId;
    private readonly object gate = new();
    public Dictionary<string, TranslationDraft> Drafts { get; }
    public HashSet<string> Failed { get; } = new();
    public string? Error { get; private set; }

    public TranslationJob(TranslationDocument document, TranslationOptions settings, ITranslationStore persistence,
        Dictionary<string, string> glossary, string? taskId = null)
    {
        this.taskId = taskId;
        doc = document;
        options = settings;
        store = persistence;
        terms = glossary;
        var mod = doc.Mod.Manifest;
        context = TranslationRow.Digest(JsonSerializer.Serialize(new
        {
            target = "zh", mod.UniqueId, mod.Name, mod.Description, options.Endpoint, options.Model,
            terms = terms.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray()
        }));
        cache = store.ReadMemory(mod.UniqueId);
        var previous = store.ReadDrafts(doc.Mod.LibraryItemId);
        Drafts = new();
        foreach (var row in doc.Rows)
            if (previous.TryGetValue(row.Id, out var d) && d.SourceHash == row.Hash && d.Original == row.Existing &&
                (d.Manual || d.ContextHash == context) && (d.Skip || Tokens.Valid(row.Source, d.Text))) Drafts[row.Id] = d;
    }

    public bool Manual(TranslationRow row) =>
        Drafts.TryGetValue(row.Id, out var d) ? d.Manual :
        cache.TryGetValue(row.Id, out var c) && c.Manual;

    public bool Changed(TranslationRow row) => cache.TryGetValue(row.Id, out var c) &&
        (c.SourceHash != row.Hash || !c.Manual && c.ContextHash != context);

    public bool Needs(TranslationRow row, TranslationMode mode)
    {
        if (Drafts.TryGetValue(row.Id, out var d) && (d.Manual || d.Skip)) return false;
        if (cache.TryGetValue(row.Id, out var old) && old.Manual)
        {
            if (old.SourceHash != row.Hash || row.Covered) return false;
            return !Drafts.ContainsKey(row.Id);
        }
        if (mode == TranslationMode.All) return taskId == null || d?.TaskId != taskId;
        if (Drafts.ContainsKey(row.Id)) return false;
        if (!row.Covered) return true;
        if (mode != TranslationMode.Changed) return false;
        return old != null && Changed(row) && (!options.PreserveChinese || old.Text == row.Existing);
    }

    public void Edit(TranslationRow row, string text) => Save(row, text, manual: true);

    public void ToggleSkip(TranslationRow row)
    {
        if (Drafts.TryGetValue(row.Id, out var current) && current.Skip && current.Text.Length == 0)
        {
            store.DeleteDraft(doc.Mod.LibraryItemId, row.Id);
            Drafts.Remove(row.Id);
            return;
        }
        var draft = current == null
            ? new TranslationDraft(row.Hash, context, "", false, true, row.Existing)
            : current with { Skip = !current.Skip };
        store.Save(doc.Mod.Manifest.UniqueId, doc.Mod.LibraryItemId, row.Id, draft, null);
        Drafts[row.Id] = draft;
        Failed.Remove(row.Id);
    }

    private void Save(TranslationRow row, string value, bool manual)
    {
        if (!Tokens.Valid(row.Source, value)) throw new InvalidDataException("Invalid placeholders.");
        lock (gate)
        {
            var draft = new TranslationDraft(row.Hash, context, value, manual, Original: row.Existing, TaskId: taskId);
            var memory = new TranslationMemory(row.Hash, context, value, manual, options.Model, DateTimeOffset.UtcNow);
            store.Save(doc.Mod.Manifest.UniqueId, doc.Mod.LibraryItemId, row.Id, draft, memory);
            Drafts[row.Id] = draft;
            cache[row.Id] = memory;
            Failed.Remove(row.Id);
        }
    }

    public async Task RunAsync(ITranslationProvider provider, IReadOnlyList<TranslationRow> selected,
        bool force, Action beforeRequest, IProgress<JobProgress> progress, CancellationToken token)
    {
        Error = null;
        int done = 0;
        var queue = new List<TranslationRow>();
        void Complete(TranslationRow row, string? error = null)
        {
            lock (gate)
            {
                if (error != null) { Failed.Add(row.Id); Error = error; }
                progress.Report(new(++done, selected.Count, Failed.Count));
            }
        }

        foreach (var row in selected)
        {
            token.ThrowIfCancellationRequested();
            if (Manual(row) || cache.TryGetValue(row.Id, out var old) && old.Manual)
            {
                if (cache.TryGetValue(row.Id, out var manual) && manual.SourceHash == row.Hash && !row.Covered)
                    Save(row, manual.Text, true);
                Complete(row);
                continue;
            }
            if (!force && options.UseCache && old != null && old.SourceHash == row.Hash &&
                old.ContextHash == context && Tokens.Valid(row.Source, old.Text))
            {
                Save(row, old.Text, false);
                Complete(row);
            }
            else if (terms.TryGetValue(row.Source, out var exact))
            {
                Save(row, exact, false);
                Complete(row);
            }
            else if (row.Source.Length > 12000 || row.Source.Contains('⟦') || row.Source.Contains('⟧'))
                Complete(row, "文本过长或含保留标记，请手动编辑");
            else queue.Add(row);
        }

        var batches = new List<List<TranslationRow>>();
        int length = 0;
        foreach (var row in queue)
        {
            if (batches.Count == 0 || batches[^1].Count >= options.Batch || length + row.Source.Length > 12000)
            {
                batches.Add([]);
                length = 0;
            }
            batches[^1].Add(row);
            length += row.Source.Length;
        }

        await Parallel.ForEachAsync(batches, new ParallelOptions { MaxDegreeOfParallelism = options.Parallel,
            CancellationToken = token }, async (batch, ct) =>
        {
            async Task<Dictionary<string, string>> Request(List<TranslationRow> rows)
            {
                var lines = rows.Select((r, i) => new PromptLine(i.ToString(), r.Id, Tokens.Mask(r.Source))).ToArray();
                var relevant = terms.Where(t => rows.Any(r => r.Source.Contains(t.Key, StringComparison.OrdinalIgnoreCase)))
                    .Take(150).ToDictionary(x => x.Key, x => x.Value);
                beforeRequest();
                var reply = await provider.TranslateAsync(new(doc.Mod.Manifest.Name, doc.Mod.Manifest.Description ?? "",
                    lines, relevant), ct);
                var result = new Dictionary<string, string>();
                for (int i = 0; i < rows.Count; i++)
                    if (reply.TryGetValue(lines[i].id, out var raw) &&
                        Tokens.Restore(rows[i].Source, raw) is { } text) result.Add(rows[i].Id, text);
                return result;
            }

            var pending = batch;
            for (int attempt = 0; attempt < (options.Retry ? 3 : 1); attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct);
                Dictionary<string, string> valid = new();
                var problem = "返回内容或占位符校验失败";
                try { valid = await Request(pending); }
                catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound or HttpStatusCode.BadRequest) { throw; }
                catch (HttpRequestException e) { problem = "网络或服务异常 " + e.StatusCode; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { problem = "接口超时"; }
                catch (Exception e) when (e is JsonException or InvalidDataException or KeyNotFoundException
                    or IndexOutOfRangeException or InvalidOperationException) { }
                var retry = new List<TranslationRow>();
                foreach (var row in pending)
                {
                    if (valid.TryGetValue(row.Id, out var text))
                    {
                        Save(row, text, false);
                        Complete(row);
                    }
                    else if (!options.Retry || attempt == 2) Complete(row, problem);
                    else retry.Add(row);
                }
                if (retry.Count == 0) return;
                pending = retry;
            }
        });
    }
}
