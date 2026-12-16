using Android.App;
using Android.Content;
using Android.Net;
using Android.Text;
using Android.Views;
using Android.Widget;
using JunimoGate.Mods;
using JunimoGate.Translation;
using System.Text.Json;
using View = Android.Views.View;
using CancellationToken = System.Threading.CancellationToken;
using OperationCanceledException = System.OperationCanceledException;

namespace JunimoGate.Android;

public sealed partial class TranslationPanel
{
    private static readonly SemaphoreSlim Exclusive = new(1, 1);
    private static readonly string[] Modes = ["增量汉化 · 补齐缺失", "更新汉化 · 新增和原文变更", "重新汉化 · 重做非人工条目"];
    private const string QueueName = "ai-queue";
    private readonly Context context;
    private readonly ISharedPreferences prefs;
    private readonly AlertDialog dialog;
    private readonly LinearLayout body;
    private readonly ScrollView scroll;
    private readonly ModLibraryRepository library;
    private readonly CancellationTokenSource life = new();
    private readonly HashSet<string>? filter;
    private TranslationMode mode;
    private AiAccount? account;
    private readonly HashSet<string> selection = [];
    private readonly Dictionary<string, ModLibraryItem> mods = new();
    private bool running;
    private int Dp(int n) => (int)(context.Resources!.DisplayMetrics!.Density * n);

    public static void AttachSettings(View view)
    {
        if (view is not ScrollView scroll || scroll.GetChildAt(0) is not LinearLayout layout) return;
        var c = view.Context!;
        var button = new Button(c) { Text = "AI 智能汉化中心" };
        var settings = new Button(c) { Text = "AI 翻译设置" };
        button.Click += (_, _) => Launch(c, null, false);
        settings.Click += (_, _) => Launch(c, null, true);
        layout.AddView(button, Math.Min(2, layout.ChildCount));
        layout.AddView(settings, Math.Min(3, layout.ChildCount));
    }

    public static void AttachMod(View view, ModManagementItem item)
    {
        if (view is not ScrollView scroll || scroll.GetChildAt(0) is not LinearLayout layout) return;
        var c = view.Context!;
        var button = new Button(c) { Text = "AI 智能汉化 · 对照编辑" };
        button.Click += (_, _) => Launch(c, item, false);
        layout.AddView(button, 0);
    }

    public static void DisplayLabels(ModManagementItem item, TextView title, TextView description)
    {
        if (item.IsBundle || item.Members.Count != 1 || title.Context == null) return;
        try
        {
            var display = TranslationStorage.Display(TranslationStorage.Prefs(title.Context), item.Members[0].LibraryItemId);
            if (!string.IsNullOrWhiteSpace(display.Name)) title.Text = display.Name + " · " + item.DisplayName;
            if (!string.IsNullOrWhiteSpace(display.Description)) description.Text = display.Description;
        }
        catch (JsonException) { /* Keep the original label. */ }
    }

    private static void Launch(Context c, ModManagementItem? item, bool settings)
    {
        try
        {
            var panel = new TranslationPanel(c, item);
            panel.dialog.Show();
            if (settings) panel.Settings();
            else panel.Home();
        }
        catch (Exception) { Toast.MakeText(c, "无法打开汉化中心，请检查应用存储。", ToastLength.Long)?.Show(); }
    }

    private TranslationPanel(Context c, ModManagementItem? item)
    {
        context = c;
        filter = item?.Members.Select(x => x.LibraryItemId).ToHashSet();
        prefs = TranslationStorage.Prefs(c);
        library = new ModLibraryRepository(Path.Combine(AndroidPrivateStorage.GetUserDataRoot(c), "mods"));
        body = new LinearLayout(c) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(18), Dp(6), Dp(18), Dp(16));
        scroll = new ScrollView(c);
        scroll.AddView(body);
        dialog = new AlertDialog.Builder(c).SetView(scroll)!.SetTitle("AI 智能汉化")!
            .SetNegativeButton("关闭", (_, _) => { })!.Create()!;
        dialog.SetCanceledOnTouchOutside(false);
        dialog.DismissEvent += (_, _) => life.Cancel();
        try { account = SettingsSecret.Load<AiAccount>(prefs, TranslationStorage.Alias); }
        catch { account = null; }
    }

    private void Page(string title)
    {
        dialog.SetTitle(title);
        body.RemoveAllViews();
        scroll.ScrollTo(0, 0);
    }
    private TextView Label(string text, int size = 14)
    {
        var v = new TextView(context) { Text = text, TextSize = size };
        if (size >= 17) v.SetTypeface(v.Typeface, global::Android.Graphics.TypefaceStyle.Bold);
        v.SetPadding(0, Dp(7), 0, Dp(6));
        body.AddView(v);
        return v;
    }
    private Button ActionButton(string text, Action run, LinearLayout? row = null)
    {
        var v = new Button(context) { Text = text };
        v.SetAllCaps(false);
        v.Click += (_, _) =>
        {
            try { run(); }
            catch (Exception e) { Notice(Explain(e)); }
        };
        if (row == null) body.AddView(v);
        else row.AddView(v, new LinearLayout.LayoutParams(0, -2, 1));
        return v;
    }
    private LinearLayout Bar()
    {
        var bar = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        body.AddView(bar);
        return bar;
    }
    private CheckBox Check(string text, bool initial)
    {
        var box = new CheckBox(context) { Text = text, Checked = initial };
        body.AddView(box);
        return box;
    }
    private EditText Field(string title, string? value, bool multi = false, bool password = false)
    {
        Label(title);
        var input = new EditText(context) { SaveEnabled = false, Text = value, TextSize = 15,
            ImportantForAutofill = ImportantForAutofill.NoExcludeDescendants };
        input.SetSingleLine(!multi);
        if (multi) input.SetMinLines(2);
        if (password) input.InputType = InputTypes.ClassText | InputTypes.TextVariationPassword;
        body.AddView(input);
        return input;
    }

    private void Notice(string text) => Toast.MakeText(context, text, ToastLength.Long)?.Show();
    private void Confirm(string title, string message, Action ok)
    {
        var prompt = new AlertDialog.Builder(context).SetTitle(title)!.SetMessage(message)!;
        prompt.SetNegativeButton("取消", (_, _) => { });
        prompt.SetPositiveButton("确认", (_, _) =>
        {
            try { if (!life.IsCancellationRequested) ok(); }
            catch (Exception e) { Notice(Explain(e)); }
        });
        prompt.Show();
    }
    private static string Explain(Exception e) => e switch
    {
        OperationCanceledException => "操作已停止，已完成的条目保存在草稿中。",
        HttpRequestException h => "AI 请求失败，请检查服务地址、模型、额度和密钥。 " + h.StatusCode,
        ArgumentException => "设置格式错误。请检查 HTTPS 地址、密钥、批量范围和术语格式。",
        InvalidDataException or JsonException => "文件、模型返回值或占位符校验失败。请复核源文和译文。",
        InvalidOperationException => "Mod 已变化或状态不可用，请返回重新扫描。",
        TranslationBlocked b => b.Message,
        _ => "操作失败，请检查网络和应用存储。"
    };

    private sealed class TranslationBlocked(string message) : Exception(message);
    private static T Host<T>(string type, string method) where T : Delegate =>
        Type.GetType($"JunimoGate.GameHost.{type}, JunimoGate.GameHost", true)!.GetMethod(method)!.CreateDelegate<T>();

    private async Task WithGameGate(IEnumerable<string> ids, Func<Task> run, CancellationToken token)
    {
        var acquire = Host<Func<Context, CancellationToken, ValueTask<IAsyncDisposable>>>(
            "GameLaunchRegistry", "AcquireModLibraryCoordinationAsync");
        var active = Host<Func<Context, bool>>("GameSessionRegistry", "IsGameProcessActive");
        var inUse = Host<Func<Context, IReadOnlyCollection<string>, CancellationToken, ValueTask<IReadOnlySet<string>>>>(
            "GameLaunchRegistry", "FindLibraryItemsInUseAsync");
        await using var lease = await acquire(context, token);
        if (active(context) || (await inUse(context, ids.ToArray(), token)).Count > 0)
            throw new TranslationBlocked("游戏正在运行或准备启动，请退出游戏后重试。");
        await run();
    }
    private void CheckNetwork(TranslationOptions options)
    {
        if (!options.Wifi) return;
        var cm = (ConnectivityManager?)context.GetSystemService(Context.ConnectivityService);
        if (cm?.GetNetworkCapabilities(cm.ActiveNetwork)?.HasTransport(TransportType.Wifi) != true)
            throw new TranslationBlocked("已启用仅 Wi-Fi，当前无法确认 Wi-Fi 连接。");
    }
    private string TermsKey(ModLibraryItem mod) => "terms-" + mod.Manifest.UniqueId;
    private TranslationDocument Read(ModLibraryItem mod)
    {
        var display = TranslationStorage.Display(prefs, mod.LibraryItemId);
        return new TranslationDocument(library, mod, display.Name, display.Description);
    }
    private TranslationJob Job(TranslationDocument doc, TranslationStorage db, string? taskId = null)
    {
        var settings = account?.Options ?? new();
        return new(doc, settings, db, Glossary.Merge(prefs.GetString("terms", "")!,
            prefs.GetString(TermsKey(doc.Mod), "")!, settings.UseTerms), taskId);
    }

    private void Settings()
    {
        Page("AI 翻译设置");
        var options = account?.Options ?? new();
        Label("兼容 OpenAI Chat Completions。手机直连服务商，API Key 使用 Android Keystore 加密。");
        var endpoint = Field("HTTPS 服务地址或完整接口", options.Endpoint);
        var model = Field("模型名称", options.Model);
        var key = Field("API Key", account?.Key, password: true);
        endpoint.TextChanged += (_, _) => key.Text = "";
        var presets = Bar();
        ActionButton("DeepSeek", () => { endpoint.Text = "https://api.deepseek.com"; model.Text = "deepseek-chat"; }, presets);
        ActionButton("OpenAI", () => { endpoint.Text = "https://api.openai.com/v1"; model.Text = "gpt-4o-mini"; }, presets);
        var batch = Field("每批条数 · 1 至 100", options.Batch.ToString());
        var parallel = Field("并发请求 · 1 至 5", options.Parallel.ToString());
        batch.InputType = parallel.InputType = InputTypes.ClassNumber;
        var cache = Check("复用本地 AI 翻译缓存", options.UseCache);
        var terms = Check("使用星露谷内置术语", options.UseTerms);
        var preserve = Check("更新时保护外部中文修订", options.PreserveChinese);
        var retry = Check("失败时自动重试两次", options.Retry);
        var wifi = Check("只在 Wi-Fi 下请求", options.Wifi);
        var global = Field("自定义术语 · 每行 英文=中文，优先于 Mod 术语", prefs.GetString("terms", ""), true);
        AiAccount Values()
        {
            if (!int.TryParse(batch.Text, out int n) || !int.TryParse(parallel.Text, out int p) ||
                string.IsNullOrWhiteSpace(key.Text)) throw new ArgumentException();
            var settings = new TranslationOptions(endpoint.Text!.Trim(), model.Text!.Trim(), n, p, cache.Checked,
                terms.Checked, retry.Checked, wifi.Checked, preserve.Checked);
            settings.ChatUri();
            Glossary.Merge(global.Text!, "", terms.Checked);
            return new(settings, key.Text!.Trim());
        }
        var result = Label("测试会发送一条示例，可能产生少量费用。");
        ActionButton("测试接口", () =>
        {
            var settings = Values();
            _ = TestProvider(settings, result);
        });
        ActionButton("保存并打开汉化中心", () =>
        {
            var value = Values();
            SettingsSecret.Save(prefs, TranslationStorage.Alias, value);
            prefs.Edit()!.PutString("terms", global.Text)!.Apply();
            account = value;
            Home();
        });
        ActionButton("清除接口密钥", () =>
        {
            prefs.Edit()!.Remove("connection")!.Apply();
            key.Text = "";
            account = null;
            Notice("已移除本机密钥");
        });
        ActionButton("返回汉化中心", Home);
    }

    private async Task TestProvider(AiAccount settings, TextView status)
    {
        if (running) return;
        running = true;
        status.Text = "正在测试…";
        try
        {
            await WithGameGate([], async () =>
            {
                CheckNetwork(settings.Options);
                using var provider = new OpenAICompatibleProvider(settings.Options, settings.Key);
                var reply = await provider.TranslateAsync(new("Example", "", [new("0", "hello", "Hello ⟦0⟧")],
                    new Dictionary<string, string>()), life.Token);
                if (!reply.TryGetValue("0", out var value) || Tokens.Restore("Hello {{playerName}}", value) == null)
                    throw new InvalidDataException();
            }, life.Token);
            if (!life.IsCancellationRequested) status.Text = "接口及占位符测试通过，请保存设置。";
        }
        catch (Exception e) { if (!life.IsCancellationRequested) status.Text = Explain(e); }
        finally { running = false; }
    }
}
