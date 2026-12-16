using Android.App;
using Android.Content;
using Android.Widget;
using JunimoGate.Mods;
using JunimoGate.Translation;
using System.Text.Json;

namespace JunimoGate.Android;

public sealed partial class TranslationPanel
{
    private void OpenEditor(ModLibraryItem mod, int page = 0, bool changes = false, string query = "") =>
        _ = EditorAsync(mod, page, changes, query);

    private async Task EditorAsync(ModLibraryItem mod, int page, bool changes, string query)
    {
        Page(mod.Manifest.Name);
        Label("读取语言文件…");
        try
        {
            var data = await Task.Run(() =>
            {
                using var db = new TranslationStorage(context);
                var doc = Read(mod);
                return (doc, job: Job(doc, db));
            }, life.Token);
            if (life.IsCancellationRequested) return;
            var (doc, job) = data;
            Page(mod.Manifest.Name);
            var menu = Bar();
            ActionButton("返回", Home, menu);
            ActionButton("专属术语", () => EditTerms(mod), menu);
            ActionButton("恢复", () => _ = HistoryAsync(mod), menu);
            var tools = Bar();
            ActionButton("导出 ZIP", () => Export(doc, job), tools).Enabled = doc.I18nCount > 0;
            var apply = ActionButton("安装草稿", () => Install([mod]), tools);
            apply.Enabled = job.Drafts.Values.Any(d => !d.Skip);
            Label("简体中文 · 修改后点「保存」才会进入草稿。跳过将保留该键原有内容。");
            var term = Field("搜索原文、键名或译文", query);
            var filters = Bar();
            ActionButton("搜索", () => OpenEditor(mod, 0, changes, term.Text!.Trim()), filters);
            ActionButton(changes ? "查看全部" : "只看草稿", () => OpenEditor(mod, 0, !changes, term.Text!.Trim()), filters);
            bool Hit(string? s) => s?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            var entries = doc.Rows.Where(x => (!changes || job.Drafts.ContainsKey(x.Id)) &&
                (Hit(x.Source) || Hit(x.Key) || Hit(x.Existing) || Hit(job.Drafts.GetValueOrDefault(x.Id)?.Text))).ToArray();
            const int size = 8;
            var pages = Math.Max(1, (entries.Length + size - 1) / size);
            page = Math.Min(page, pages - 1);
            Label($"第 {page + 1}/{pages} 页 · {entries.Length} 条", 16);
            foreach (var row in entries.Skip(page * size).Take(size))
            {
                var draft = job.Drafts.GetValueOrDefault(row.Id);
                var mark = draft?.Skip == true ? "已跳过" : job.Manual(row) ? "人工修订" :
                    draft != null ? "草稿" : row.Covered ? "已汉化" : "待汉化";
                var caption = Label(mark + (job.Changed(row) ? " · 来源或术语变更" : "") +
                      (row.File == TranslationRow.Display ? " · 仅在启动器显示" : ""), 16);
                Label(row.Key + "\n" + row.Source).SetTextIsSelectable(true);
                if (draft != null && row.Existing != null) Label("当前译文 · " + row.Existing);
                var edit = Field("简体中文", draft is { Text.Length: > 0 } ? draft.Text : row.Existing, true);
                var feedback = Label("");
                var actions = Bar();
                Button? skip = null, retry = null;
                void Refresh(TranslationJob current)
                {
                    job = current;
                    var skipped = job.Drafts.GetValueOrDefault(row.Id)?.Skip == true;
                    skip!.Text = skipped ? "取消跳过" : "跳过";
                    retry!.Enabled = !job.Manual(row);
                    apply.Enabled = job.Drafts.Values.Any(d => !d.Skip);
                    caption.Text = (skipped ? "已跳过" : job.Manual(row) ? "人工修订" :
                        job.Drafts.ContainsKey(row.Id) ? "草稿" : row.Covered ? "已汉化" : "待汉化") +
                        (row.File == TranslationRow.Display ? " · 仅在启动器显示" : "");
                }
                ActionButton("保存", () =>
                {
                    if (!Tokens.Valid(row.Source, edit.Text!))
                    {
                        feedback.Text = "译文不能为空，请保留所有占位符、控制符和换行顺序。";
                        return;
                    }
                    using var db = new TranslationStorage(context);
                    var current = Job(doc, db);
                    current.Edit(row, edit.Text!);
                    Refresh(current);
                    edit.ClearFocus();
                    feedback.Text = "已保存人工草稿";
                }, actions);
                skip = ActionButton(draft?.Skip == true ? "取消跳过" : "跳过", () =>
                {
                    using var db = new TranslationStorage(context);
                    var current = Job(doc, db);
                    current.ToggleSkip(row);
                    Refresh(current);
                    feedback.Text = "";
                }, actions);
                retry = ActionButton("重译", () =>
                {
                    if (account == null) { Settings(); return; }
                    Confirm("重译这一条", $"将这一条原文、键名、Mod 名称与简介发给 {account.Options.ChatUri().Host}。",
                        () => _ = RunBatch([mod.LibraryItemId], TranslationMode.All, null, row.Id));
                }, actions);
                retry.Enabled = !job.Manual(row);
            }
            var navigation = Bar();
            ActionButton("上一页", () => OpenEditor(mod, page - 1, changes, query), navigation).Enabled = page > 0;
            ActionButton("下一页", () => OpenEditor(mod, page + 1, changes, query), navigation).Enabled = page + 1 < pages;
            ActionButton("返回汉化中心", Home);
        }
        catch (Exception e) { if (!life.IsCancellationRequested) { Label(Explain(e)); ActionButton("返回", Home); } }
    }

    private void EditTerms(ModLibraryItem mod)
    {
        Page("Mod 专属术语");
        var key = TermsKey(mod);
        var field = Field("每行 英文=中文 · 例如 Farm=农场", prefs.GetString(key, ""), true);
        Label("个人术语优先，其次为该 Mod 的专属术语，再使用内置术语和模型翻译。");
        ActionButton("保存", () =>
        {
            Glossary.Merge("", field.Text!, false);
            prefs.Edit()!.PutString(key, field.Text)!.Apply();
            OpenEditor(mod);
        });
        ActionButton("返回", () => OpenEditor(mod));
    }

    private void Export(TranslationDocument doc, TranslationJob job)
    {
        var bytes = doc.MakeArchive(job.Drafts);
        var filename = $"JG-{doc.Mod.LibraryItemId[..8]}-zh-{DateTime.UtcNow:yyyyMMddHHmmss}.zip";
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var resolver = context.ContentResolver!;
            using var values = new ContentValues();
            values.Put("_display_name", filename);
            values.Put("mime_type", "application/zip");
            values.Put("is_pending", 1);
            var uri = resolver.Insert(global::Android.Provider.MediaStore.Downloads.ExternalContentUri!, values)
                ?? throw new IOException();
            try
            {
                using (var stream = resolver.OpenOutputStream(uri) ?? throw new IOException()) stream.Write(bytes);
                values.Clear();
                values.Put("is_pending", 0);
                if (resolver.Update(uri, values, null, null) != 1) throw new IOException();
                Notice("已导出到下载目录 · " + filename);
            }
            catch { resolver.Delete(uri, null, null); throw; }
        }
        else
        {
            var cache = Directory.CreateDirectory(Path.Combine(context.CacheDir!.AbsolutePath, "shared-logs"));
            var path = Path.Combine(cache.FullName, filename);
            File.WriteAllBytes(path, bytes);
            var provider = Type.GetType("AndroidX.Core.Content.FileProvider, Xamarin.AndroidX.Core", true)!;
            var method = provider.GetMethods().Single(m => m.Name == "GetUriForFile" && m.GetParameters().Length == 3);
            var uri = (global::Android.Net.Uri)method.Invoke(null, [context, context.PackageName + ".fileprovider", new Java.IO.File(path)])!;
            var share = new Intent(Intent.ActionSend);
            share.SetType("application/zip");
            share.PutExtra(Intent.ExtraStream, uri);
            share.ClipData = ClipData.NewRawUri(filename, uri);
            share.AddFlags(ActivityFlags.GrantReadUriPermission);
            context.StartActivity(Intent.CreateChooser(share, "导出 ZIP"));
        }
    }

    private void Install(ModLibraryItem[] items)
    {
        if (items.Length == 0) return;
        Confirm($"安装 {items.Length} 个 Mod 的草稿",
            "将合并并写入 i18n/zh.json，同名键将使用已选译文。显示名称和简介只保存在启动器内。可从汉化记录恢复。",
            () => _ = ApplyAsync(items));
    }

    private async Task ApplyAsync(ModLibraryItem[] items)
    {
        if (running || !Exclusive.Wait(0)) { Notice("请等待当前任务结束"); return; }
        running = true;
        Page("安装汉化补丁");
        var status = Label("检查文件和游戏状态…");
        int count = 0;
        var token = life.Token;
        try
        {
            await WithGameGate(items.Select(x => x.LibraryItemId), () => Task.Run(async () =>
            {
                using var db = new TranslationStorage(context);
                foreach (var mod in items)
                {
                    token.ThrowIfCancellationRequested();
                    var doc = Read(mod);
                    var job = Job(doc, db);
                    var selected = doc.Rows.Where(row => job.Drafts.GetValueOrDefault(row.Id) is { Skip: false }).ToList();
                    if (selected.Count == 0) continue;
                    doc.CheckUnchanged();
                    if (selected.Any(row => row.File == TranslationRow.Default))
                        await doc.InstallAsync(library, job.Drafts, token);
                    var old = TranslationStorage.Display(prefs, mod.LibraryItemId);
                    var display = old;
                    foreach (var entry in selected.Where(row => row.File == TranslationRow.Display))
                    {
                        var text = job.Drafts[entry.Id].Text;
                        display = entry.Key == "Name" ? display with { Name = text } : display with { Description = text };
                    }
                    if (display != old)
                        prefs.Edit()!.PutString("display-" + mod.LibraryItemId, JsonSerializer.Serialize(display))!.Apply();
                    db.ClearDrafts(mod.LibraryItemId);
                    count++;
                }
            }, token), token);
            if (!token.IsCancellationRequested)
                status.Text = $"已安装 {count} 个 Mod。重新打开 Mod 页面查看记录和中文名称。";
        }
        catch (Exception e) { if (!token.IsCancellationRequested) status.Text = $"已安装 {count} 个。{Explain(e)}"; }
        finally { Exclusive.Release(); running = false; }
        if (!token.IsCancellationRequested) ActionButton("返回汉化中心", Home);
    }

    private async Task HistoryAsync(ModLibraryItem mod)
    {
        Page("汉化记录与恢复");
        try
        {
            var history = new ModTranslationHistoryRepository(library);
            var entries = await Task.Run(async () => await history.ListAsync([mod.LibraryItemId], life.Token));
            if (life.IsCancellationRequested) return;
            ActionButton("重置启动器名称和简介", () =>
            {
                prefs.Edit()!.Remove("display-" + mod.LibraryItemId)!.Apply();
                Notice("已恢复原文");
            });
            if (entries.Count == 0) Label("暂无语言文件安装记录");
            foreach (var entry in entries.OrderByDescending(x => x.InstalledAtUtc))
            {
                Label($"{entry.InstalledAtUtc.ToLocalTime():g} · {entry.SourceArchiveName}\n共 {entry.FileCount} 个文件");
                ActionButton("恢复此前版本", () => Confirm("恢复汉化补丁",
                    $"将恢复这条记录涉及的 {entry.AffectedLibraryItemIds.Count} 个 Mod 的语言文件。", () => _ = Restore(entry)));
            }
            ActionButton("返回", () => OpenEditor(mod));
        }
        catch (Exception e) { if (!life.IsCancellationRequested) Label(Explain(e)); }
    }

    private async Task Restore(ModTranslationInstallationSummary record)
    {
        try
        {
            await WithGameGate(record.AffectedLibraryItemIds, () => Task.Run(async () =>
            {
                await new ModTranslationHistoryRepository(library).RestoreAsync(record.InstallationId, life.Token);
            }), life.Token);
            if (!life.IsCancellationRequested) { Notice("语言文件已恢复"); Home(); }
        }
        catch (Exception e) { if (!life.IsCancellationRequested) Notice(Explain(e)); }
    }
}
