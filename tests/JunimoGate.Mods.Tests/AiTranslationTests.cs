using System.IO.Compression;
using System.Text.Json;
using JunimoGate.Translation;
using JunimoGate.Tests;

internal static partial class ModTranslationInstallTests
{
    private sealed class LocalMemory : ITranslationStore
    {
        public readonly Dictionary<string, TranslationMemory> Memory = new();
        public readonly Dictionary<string, TranslationDraft> Drafts = new();
        public Dictionary<string, TranslationMemory> ReadMemory(string uniqueId) => new(Memory);
        public Dictionary<string, TranslationDraft> ReadDrafts(string libraryId) => new(Drafts);
        public void DeleteDraft(string libraryId, string id) => Drafts.Remove(id);
        public void ClearDrafts(string libraryId) => Drafts.Clear();
        public void Save(string uniqueId, string libraryId, string id, TranslationDraft draft, TranslationMemory? memory)
        {
            Drafts[id] = draft;
            if (memory != null) Memory[id] = memory;
        }
    }

    private sealed class SampleProvider : ITranslationProvider
    {
        public List<int> Counts { get; } = [];
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(TranslationRequest request, CancellationToken token)
        {
            Counts.Add(request.Lines.Count);
            return Task.FromResult<IReadOnlyDictionary<string,string>>(request.Lines.ToDictionary(
                x => x.id, x => x.text.Contains('⟦') ? (Counts.Count == 1 ? "丢失变量" : "你好⟦0⟧") : "译文"));
        }
    }

    public static void ValidateAiTokens()
    {
        const string input = "Hello {{name}} {{i18n:x}} @ $h $s $a #$b#\\n\n(O)388 {0:N2}!";
        var masked = Tokens.Mask(input);
        TestHarness.False(masked.Contains("name"));
        TestHarness.Equal(input.Replace("Hello", "你好"), Tokens.Restore(input, masked.Replace("Hello", "你好"))!);
        TestHarness.True(Tokens.Valid("Get (O)388", "获得(O)388个"));
        TestHarness.True(Tokens.Restore("Hi @ {{a}}", "你好⟦1⟧⟦0⟧") == null);
        TestHarness.True(Tokens.Restore("Hi @", "你好⟦0⟧⟦0⟧") == null);
        TestHarness.False(Tokens.Valid(input, input.Replace("$h", "$a")));
        TestHarness.False(Tokens.Useful("中文{{name}}"));
        TestHarness.Equal("自定", Glossary.Merge("Junimo=自定", "junimo=专用", true)["Junimo"]);
        TestHarness.Equal("专用", Glossary.Merge("", "junimo=专用", true)["Junimo"]);
        TestHarness.Equal("祝尼魔", Glossary.Merge("", "", true)["Junimo"]);
    }

    public static void AiDraftsRetryAndRestore()
    {
        using var fixture = new Fixture();
        const string zh = """{"old":"保留","extra":"已有","number":42}""";
        var mod = fixture.ImportSingle("Example.Auto", "Automate",
            (TranslationRow.Default, """{"old":"Old","one":"Hi {{player}}","two":"Hello","n":24,"cn":"中文",}"""),
            (TranslationDocument.Output, zh));
        var root = fixture.Repository.Layout.GetItemFilesDirectory(mod.LibraryItemId);
        var path = Path.Combine(root, TranslationDocument.Output);
        var manifest = File.ReadAllText(Path.Combine(root, "manifest.json"));
        var doc = new TranslationDocument(fixture.Repository, mod);
        TestHarness.Equal(3, doc.I18nCount);
        var db = new LocalMemory();
        var job = new TranslationJob(doc, new(), db, new(), "first");
        var selected = doc.Rows.Where(x => x.File == TranslationRow.Default && job.Needs(x, TranslationMode.Missing)).ToArray();
        TestHarness.Equal(2, selected.Length);
        var provider = new SampleProvider();
        job.RunAsync(provider, selected, false, () => {}, new Progress<JobProgress>(), default).GetAwaiter().GetResult();
        TestHarness.True(provider.Counts.SequenceEqual(new[] {2,1}));
        TestHarness.Equal(0, job.Failed.Count);
        TestHarness.Equal(zh, File.ReadAllText(path));
        var resumed = new TranslationJob(doc, new(), db, new(), "first");
        TestHarness.True(selected.All(x => !resumed.Needs(x, TranslationMode.All)));
        var fresh = new TranslationJob(doc, new(), db, new(), "second");
        TestHarness.True(selected.All(x => fresh.Needs(x, TranslationMode.All)));
        TestHarness.Throws<InvalidDataException>(() => resumed.Edit(selected[0], "少了占位符"));
        resumed.Edit(selected[1], "手动");
        TestHarness.False(resumed.Needs(selected[1], TranslationMode.All));
        resumed.ToggleSkip(selected[1]);
        TestHarness.True(resumed.Drafts[selected[1].Id].Skip);
        resumed.ToggleSkip(selected[1]);
        TestHarness.Equal("手动", resumed.Drafts[selected[1].Id].Text);
        resumed.Edit(doc.Rows.First(x => x.File == TranslationRow.Display), "显示名称");
        using var zip = new ZipArchive(new MemoryStream(doc.MakeArchive(resumed.Drafts)));
        TestHarness.Equal(TranslationDocument.Output, zip.Entries.Single().FullName);
        doc.InstallAsync(fixture.Repository, resumed.Drafts, default).GetAwaiter().GetResult();
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        TestHarness.Equal("保留", json.RootElement.GetProperty("old").GetString()!);
        TestHarness.Equal("已有", json.RootElement.GetProperty("extra").GetString()!);
        TestHarness.Equal(42, json.RootElement.GetProperty("number").GetInt32());
        TestHarness.Equal("你好{{player}}", json.RootElement.GetProperty("one").GetString()!);
        TestHarness.Equal("手动", json.RootElement.GetProperty("two").GetString()!);
        TestHarness.Equal(manifest, File.ReadAllText(Path.Combine(root, "manifest.json")));
        TestHarness.Throws<InvalidOperationException>(() => doc.MakeArchive(resumed.Drafts));
        var reread = new TranslationDocument(fixture.Repository, mod);
        TestHarness.False(new TranslationJob(reread, new(), db, new()).Drafts.ContainsKey(selected[0].Id));
        var installation = fixture.Translations.ListAsync().AsTask().GetAwaiter().GetResult().Single();
        fixture.Translations.RestoreAsync(installation.InstallationId).AsTask().GetAwaiter().GetResult();
        TestHarness.Equal(zh, File.ReadAllText(path));
        db.ClearDrafts(mod.LibraryItemId);
        var cached = new TranslationJob(doc, new(), db, new());
        cached.RunAsync(provider, selected, false, () => throw new Exception("Cache miss"),
            new Progress<JobProgress>(), default).GetAwaiter().GetResult();
        TestHarness.Equal("手动", cached.Drafts[selected[1].Id].Text);
        TestHarness.Equal(2, provider.Counts.Count);
    }

    public static void AiChangedAndNew()
    {
        using var fixture = new Fixture();
        var original = Enumerable.Range(0, 1000).ToDictionary(n => "item" + n, n => "Name " + n);
        var mod = fixture.ImportSingle("Example.Update", "Update", (TranslationRow.Default, JsonSerializer.Serialize(original)),
            (TranslationDocument.Output, JsonSerializer.Serialize(original.ToDictionary(x => x.Key, x => "译文"))));
        var doc = new TranslationDocument(fixture.Repository, mod);
        var db = new LocalMemory();
        var job = new TranslationJob(doc, new(), db, new());
        var rows = doc.Rows.Where(x => x.File == TranslationRow.Default).ToArray();
        job.RunAsync(new SampleProvider(), rows, true, () => {}, new Progress<JobProgress>(), default).GetAwaiter().GetResult();
        db.ClearDrafts(mod.LibraryItemId);
        for (int n = 0; n < 20; n++) original["item" + n] = "Changed " + n;
        for (int n = 1000; n < 1050; n++) original.Add("item" + n, "New " + n);
        var root = fixture.Repository.Layout.GetItemFilesDirectory(mod.LibraryItemId);
        File.WriteAllText(Path.Combine(root, TranslationRow.Default), JsonSerializer.Serialize(original));
        var after = new TranslationDocument(fixture.Repository, mod);
        var next = new TranslationJob(after, new(), db, new());
        var all = after.Rows.Where(x => x.File == TranslationRow.Default).ToArray();
        TestHarness.Equal(70, all.Count(x => next.Needs(x, TranslationMode.Changed)));
        TestHarness.Equal(50, all.Count(x => next.Needs(x, TranslationMode.Missing)));
        TestHarness.Equal(1050, all.Count(x => next.Needs(x, TranslationMode.All)));
        var other = new TranslationJob(after, new(), db, new() { ["Keg"] = "小桶" });
        TestHarness.Equal(1050, all.Count(x => other.Needs(x, TranslationMode.Changed)));
        File.WriteAllText(Path.Combine(root, TranslationRow.Default), """{"Foo":"Hello","foo":"world"}""");
        TestHarness.Throws<InvalidDataException>(() => new TranslationDocument(fixture.Repository, mod));
    }

    private sealed class FakeChat : HttpMessageHandler
    {
        public string Reply = """{"0":"你好"}""";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            TestHarness.Equal("https://example.org/v1/chat/completions", req.RequestUri!.AbsoluteUri);
            TestHarness.Equal("Bearer example-key", req.Headers.Authorization!.ToString());
            var body = await req.Content!.ReadAsStringAsync(token);
            TestHarness.False(body.Contains("example-key"));
            TestHarness.True(body.Contains("Hello"));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new {choices = new[] {new {message = new {content = Reply}}}}))
            };
        }
    }

    public static void AiApiContract()
    {
        TestHarness.Throws<ArgumentException>(() => new TranslationOptions("http://example.org").ChatUri());
        TestHarness.Throws<ArgumentException>(() => new TranslationOptions("https://user@example.org").ChatUri());
        var chat = new FakeChat();
        using var provider = new OpenAICompatibleProvider(new("https://example.org/v1/"), "example-key", chat);
        var request = new TranslationRequest("Mod", "Description", [new("0","test","Hello")], new Dictionary<string,string>());
        TestHarness.Equal("你好", provider.TranslateAsync(request, default).GetAwaiter().GetResult()["0"]);
        foreach (var bad in new[] { """{"0":"一","0":"二"}""", """{"../manifest.json":"三"}""", """{"0":4}""" })
        {
            chat.Reply = bad;
            TestHarness.Throws<InvalidDataException>(() => provider.TranslateAsync(request, default).GetAwaiter().GetResult());
        }
    }
}
