using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using System.Security.Cryptography;

// Mirror the source hooks in the pinned 0.3.1 launcher. A full app build compiles them directly.
static void Check(string file, string anchor, string hook, string sha)
{
    var source = File.ReadAllText("src/JunimoGate.App/" + file + ".cs");
    if (source.Split(hook).Length != 2 || !source.Contains(anchor + "\n" + hook) ||
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.Replace(hook, "")))) != sha)
        throw new InvalidDataException($"Unexpected {file} change. Use a full app build.");
}
Check("SettingsFragment", "cleanupButton.Click += OnCleanupClicked;",
    "        WebDavPanel.Attach(view);\n        TranslationPanel.AttachSettings(view);\n",
    "C2F999ECAEF1A05EB69B0D54E4289C1D2D43FDE778A63BEC9D882209470EAAF8");
Check("ModsFragment", "dialog.SetTitle(Resource.String.mod_translation_manage_title);",
    "        TranslationPanel.AttachMod(view, item);\n",
    "64F86AD6170DA40CA7B9A10C4655E41D220B91A8B37E80D47F1A15FA9CF8630E");
Check("ModsFragment.Adapter", "moreButton.Enabled = interactionEnabled;",
    "            TranslationPanel.DisplayLabels(value, title, description);\n",
    "E2F1C55766C63F34C5111ABBD0FFC744CA54388E318EE6D3D7D6DD3C58CF92C6");

using var app = ModuleDefMD.Load(args[0]);
using var android = ModuleDefMD.Load(args[1]);
var tokens = app.GetTypes().SelectMany(t => t.Methods).ToDictionary(m => m.MDToken.Raw, m => m.FullName);
var entries = new List<(uint Token, string Hook)>();
Instruction Call(MethodDef caller, string name, params string[] parameters)
{
    var type = name == "Attach" ? "WebDavPanel" : "TranslationPanel";
    var target = android.Find("JunimoGate.Android." + type, false).Methods.Single(m =>
        m.Name == name && m.IsStatic && m.IsPublic && m.ReturnType.FullName == "System.Void" &&
        m.MethodSig.Params.Select(p => p.FullName).SequenceEqual(parameters));
    entries.Add((caller.MDToken.Raw, target.FullName));
    return Instruction.Create(OpCodes.Call, new Importer(app).Import(target));
}
static void Insert(MethodDef method, Instruction before, params Instruction[] additions)
{
    var il = method.Body.Instructions;
    il.SimplifyBranches();
    var pos = il.IndexOf(before);
    foreach (var instruction in additions) il.Insert(pos++, instruction);
    il.OptimizeBranches();
}
static Instruction Exit(MethodDef method) => method.Body.Instructions.Single(i => i.OpCode == OpCodes.Ret);

var settings = app.Find("JunimoGate.App.SettingsFragment", false).Methods.Single(m => m.Name == "OnViewCreated");
if (settings.Body.Instructions[^2].Operand is not IMethod last || last.Name != "add_Click")
    throw new InvalidDataException("Unexpected 0.3.1 settings layout.");
var view = settings.MethodSig.Params[0].FullName;
Insert(settings, Exit(settings), Instruction.Create(OpCodes.Ldarg_1), Call(settings, "Attach", view),
    Instruction.Create(OpCodes.Ldarg_1), Call(settings, "AttachSettings", view));

var manage = app.Find("JunimoGate.App.ModsFragment", false).Methods.Single(m => m.Name == "ShowTranslationManagement");
var setView = manage.Body.Instructions.Single(i => i.Operand is IMethod m && m.Name == "SetView" &&
    m.MethodSig.Params.Count == 1 && m.MethodSig.Params[0].FullName == view);
// Keep the builder and its original view on the evaluation stack.
Insert(manage, setView, Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Ldarg_1),
    Call(manage, "AttachMod", view, manage.MethodSig.Params[0].FullName));

var holder = app.GetTypes().Single(t => t.Name == "ModLibraryViewHolder" && t.DeclaringType.Name == "ModLibraryAdapter");
var bind = holder.Methods.Single(m => m.Name == "Bind");
var title = holder.Fields.Single(f => f.Name == "title");
var description = holder.Fields.Single(f => f.Name == "description");
Insert(bind, Exit(bind), Instruction.Create(OpCodes.Ldarg_1),
    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, title),
    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, description),
    Call(bind, "DisplayLabels", bind.MethodSig.Params[0].FullName, title.FieldType.FullName, description.FieldType.FullName));

var options = new ModuleWriterOptions(app);
options.MetadataOptions.Flags |= MetadataFlags.PreserveAll;
app.Write(args[2], options);
using var result = ModuleDefMD.Load(args[2]);
var methods = result.GetTypes().SelectMany(t => t.Methods).ToDictionary(m => m.MDToken.Raw);
if (tokens.Count != methods.Count || tokens.Any(p => methods[p.Key].FullName != p.Value))
    throw new InvalidDataException("Launcher method token changed.");
foreach (var entry in entries)
    if (methods[entry.Token].Body.Instructions.Count(i => i.OpCode == OpCodes.Call &&
        i.Operand is IMethod m && m.FullName == entry.Hook) != 1)
        throw new InvalidDataException("Missing launcher entry " + entry.Hook);
Console.WriteLine($"Verified {entries.Count} launcher hooks and {tokens.Count} launcher method tokens.");
