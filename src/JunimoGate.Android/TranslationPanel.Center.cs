using Android.Widget;
using JunimoGate.Mods;
using JunimoGate.Translation;
using System.Text.Json;

namespace JunimoGate.Android;

public sealed partial class TranslationPanel
{
    private sealed record Summary(ModLibraryItem Mod, int Total, int Covered, int I18n, int Pending, int DraftCount, bool Invalid);
    private void Home() => _ = ScanAsync();

    private async Task ScanAsync()
    {
        Page("AI 智能汉化中心");
        Label("正在扫描 Mod 库与本地译文…");
        try
        {
            var list = await Task.Run(async () =>
            {
                using var db = new TranslationStorage(context);
                var index = await library.ReadAsync(life.Token);
                var result = new List<Summary>();
                foreach (var mod in index.Items.OrderBy(m => m.Manifest.Name))
                {
                    life.Token.ThrowIfCancellationRequested();
                    if (filter != null && !filter.Contains(mod.LibraryItemId)) continue;
                    try
                    {
                        var doc = Read(mod);
                        var job = Job(doc, db);
                        result.Add(new(mod, doc.Rows.Count, doc.Covered, doc.I18nCount,
                            doc.Rows.Count(row => job.Needs(row, mode)), job.Drafts.Values.Count(d => !d.Skip), false));
                    }
                    catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or JsonException)
                    {
                        result.Add(new(mod, 0, 0, 0, 0, 0, true));
                    }
                }
                return result;
            }, life.Token);
            if (life.IsCancellationRequested) return;
            mods.Clear();
            foreach (var row in list) mods.Add(row.Mod.LibraryItemId, row.Mod);
            if (list.Count == 1 && !list[0].Invalid) selection.Add(list[0].Mod.LibraryItemId);
            Overview(list);
        }
        catch (Exception e) { if (!life.IsCancellationRequested) Label(Explain(e)); }
    }

    private void Overview(List<Summary> rows)
    {
        Page(filter == null ? "批量汉化中心" : "AI 智能汉化");
        var covered = rows.Sum(x => x.Covered);
        var total = rows.Sum(x => x.Total);
        Label(total == 0 ? "暂无可翻译文本" : $"{100d * covered / total:F1}%   ·   已汉化 {covered} / {total}", 21);
        var count = rows.Count(x => x.Total > 0 && x.Total == x.Covered);
        Label($"共 {rows.Count} 个 Mod  ·  完全汉化 {count}  ·  待补充 {rows.Count(x => x.Covered < x.Total)}\n简体中文 · i18n/zh.json 与启动器显示名称、简介");
        ActionButton(account == null ? "配置 AI 服务" : $"翻译设置 · {account.Options.Model}", Settings);
        var modes = new RadioGroup(context) { Orientation = Orientation.Vertical };
        body.AddView(modes);
        for (int i = 0; i < Modes.Length; i++)
        {
            var candidate = (TranslationMode)i;
            var option = new RadioButton(context) { Text = Modes[i], Checked = candidate == mode };
            option.Click += (_, _) => { if (mode != candidate) { mode = candidate; Home(); } };
            modes.AddView(option);
        }
        if (prefs.GetString(QueueName, null) is { } json && JsonSerializer.Deserialize<AiQueue>(json) is { } pending &&
            pending.Ids.All(mods.ContainsKey))
        {
            Label($"上次任务 · {pending.Status} · {pending.Index}/{pending.Ids.Length} 个 Mod");
            ActionButton("继续未完成任务", () => Begin(pending.Ids, pending.Mode, pending.TaskId));
        }
        var stats = Label("", 16);
        var buttons = Bar();
        var boxes = new List<CheckBox>();
        string[] Selected() => rows.Where(x => selection.Contains(x.Mod.LibraryItemId) &&
            x.Pending > 0).Select(x => x.Mod.LibraryItemId).ToArray();
        var launch = ActionButton("翻译后预览", () => Begin(Selected(), mode));
        var direct = ActionButton("一键汉化并安装", () => Begin(Selected(), mode, autoInstall: true));
        var install = ActionButton("安装已选草稿", () => Install(rows.Where(x => selection.Contains(x.Mod.LibraryItemId)
            && x.DraftCount > 0).Select(x => x.Mod).ToArray()));
        void Refresh()
        {
            var selected = rows.Where(x => selection.Contains(x.Mod.LibraryItemId)).ToArray();
            int planned = selected.Sum(x => x.Pending);
            stats.Text = $"已选 {selected.Length} 个 · 待处理 {planned} 条 · 草稿 {selected.Sum(x => x.DraftCount)} 条";
            direct.Enabled = launch.Enabled = planned > 0;
            install.Enabled = selected.Any(x => x.DraftCount > 0);
        }
        ActionButton("选择待处理", () =>
        {
            for (int i = 0; i < rows.Count; i++) boxes[i].Checked = rows[i].Pending > 0 || rows[i].DraftCount > 0;
        }, buttons);
        ActionButton("清空选择", () => { foreach (var box in boxes) box.Checked = false; }, buttons);
        Label("人工译文始终优先。更新模式比较原文与缓存记录，已有外部中文默认保留。");
        foreach (var row in rows)
        {
            var mod = row.Mod;
            var id = mod.LibraryItemId;
            var box = Check($"{mod.Manifest.Name}  ·  {mod.Manifest.Version}", selection.Contains(id));
            boxes.Add(box);
            box.Enabled = !row.Invalid && row.Total > 0;
            box.CheckedChange += (_, _) =>
            {
                if (box.Checked) selection.Add(id);
                else selection.Remove(id);
                Refresh();
            };
            if (row.Invalid) { Label("语言文件异常或超过上限，未修改。"); continue; }
            if (row.Total == 0) { Label("未检测到可翻译的英文文本"); continue; }
            body.AddView(new ProgressBar(context, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
                { Max = row.Total, Progress = row.Covered });
            string scope = row.I18n == 0 ? "仅启动器显示文本" : $"i18n {row.I18n} 条";
            Label($"{row.Covered}/{row.Total} · {scope} · 待处理 {row.Pending} · 草稿 {row.DraftCount}");
            ActionButton("对照编辑 · 预览 · 导出与恢复", () => OpenEditor(mod));
        }
        Refresh();
    }

    private void Begin(string[] ids, TranslationMode chosen, string? previous = null, bool autoInstall = false)
    {
        if (account == null) { Settings(); return; }
        if (ids.Length == 0) return;
        var options = account.Options;
        var warning = chosen == TranslationMode.All ? "重新汉化会重做已有的非人工翻译。\n" : "";
        if (previous == null && prefs.Contains(QueueName)) warning += "将替换上次任务队列，已保存草稿仍可编辑。\n";
        var ending = autoInstall
            ? "全部翻译成功后立即安装这些 Mod 的全部有效草稿，包括此前保存的修改。合并覆盖 i18n/zh.json 同名键，可从记录恢复。"
            : "完成后先预览，确认安装才会更改语言文件。";
        Confirm(previous != null ? "继续汉化" : autoInstall ? "确认汉化并安装" : "开始 AI 汉化",
            warning + $"将 {ids.Length} 个 Mod 的名称、简介、待译键值及相关术语发送给 {options.ChatUri().Host} 的 {options.Model}。可能产生费用。" + ending,
            () => _ = RunBatch(ids, chosen, previous, autoInstall: autoInstall));
    }

    private void SaveQueue(AiQueue queue) =>
        prefs.Edit()!.PutString(QueueName, JsonSerializer.Serialize(queue))!.Apply();

    private async Task RunBatch(string[] ids, TranslationMode chosen, string? previous, string? single = null, bool autoInstall = false)
    {
        if (running || !Exclusive.Wait(0)) { Notice("已有汉化任务进行中"); return; }
        running = true;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        var token = cancel.Token;
        bool discard = false;
        int position = 0, failures = 0, completed = 0;
        string? error = null;
        var saved = account!;
        string taskId = previous ?? Guid.NewGuid().ToString("N");
        Page("正在汉化");
        var header = Label("准备中…", 17);
        var meter = new ProgressBar(context, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal);
        body.AddView(meter);
        var status = Label("");
        Label("每条校验通过后立即保存到本机。暂停或关闭后，下次进入汉化中心可继续。");
        ActionButton("暂停并保存", cancel.Cancel);
        ActionButton("取消任务 · 保留已有草稿", () => { discard = true; cancel.Cancel(); });
        try
        {
            if (single == null) SaveQueue(new(ids, chosen, 0, "待继续", taskId));
            using var provider = new OpenAICompatibleProvider(saved.Options, saved.Key);
            await WithGameGate(ids, async () =>
            {
                for (int n = 0; n < ids.Length; n++)
                {
                    token.ThrowIfCancellationRequested();
                    var mod = mods[ids[n]];
                    header.Text = $"{n + 1}/{ids.Length} · {mod.Manifest.Name}";
                    meter.Progress = 0;
                    var progress = new Progress<JobProgress>(p =>
                    {
                        if (life.IsCancellationRequested || !running) return;
                        meter.Max = Math.Max(1, p.Total);
                        meter.Progress = p.Done;
                        status.Text = $"本组 {p.Done}/{p.Total} · 失败 {p.Failed}";
                    });
                    var result = await Task.Run(async () =>
                    {
                        using var db = new TranslationStorage(context);
                        var doc = Read(mod);
                        var job = Job(doc, db, taskId);
                        var targets = doc.Rows.Where(row => single != null ? row.Id == single :
                            job.Needs(row, chosen)).ToArray();
                        await job.RunAsync(provider, targets, chosen == TranslationMode.All || single != null,
                            () => CheckNetwork(saved.Options), progress, token);
                        return (job.Error, Failed: job.Failed.Count, Done: targets.Length - job.Failed.Count);
                    }, token);
                    completed += result.Done;
                    failures += result.Failed;
                    error = result.Error ?? error;
                    position = n + 1;
                    if (single == null) SaveQueue(new(ids, chosen, position, "待继续", taskId));
                }
            }, token);
        }
        catch (Exception e) { error = Explain(e); }
        finally
        {
            Exclusive.Release();
            running = false;
            if (single == null)
            {
                if (discard || error == null) prefs.Edit()!.Remove(QueueName)!.Apply();
                else SaveQueue(new(ids, chosen, position, token.IsCancellationRequested ? "已暂停" : "有失败条目", taskId));
            }
        }
        if (life.IsCancellationRequested) return;
        if (autoInstall && error == null && !token.IsCancellationRequested)
        {
            await ApplyAsync(ids.Select(id => mods[id]).ToArray());
            return;
        }
        Page(error == null ? "汉化完成" : "任务已停止或有失败条目");
        Label($"已完成 {completed} 条 · 失败 {failures} 条", 18);
        if (error != null) Label(error);
        Label("尚未安装，原文件保持不变。草稿可在对照编辑中修改、跳过或重译。");
        if (error != null && !discard)
            ActionButton("继续或重试失败条目", () => _ = RunBatch(ids, chosen, taskId, single));
        if (ids.Length == 1) ActionButton("预览与编辑", () => OpenEditor(mods[ids[0]]));
        if (!discard && error == null)
            ActionButton("安装本次草稿", () => Install(ids.Select(id => mods[id]).ToArray()));
        ActionButton("返回汉化中心", Home);
    }
}
