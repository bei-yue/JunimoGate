using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using System.Security.Cryptography;

// Mirror the sole SettingsFragment source change in the pinned 0.3.1 launcher.
// The full app build compiles SettingsFragment.cs directly and does not use this tool.
const string hook = "        WebDavPanel.Attach(view);\n";
var source = File.ReadAllText("src/JunimoGate.App/SettingsFragment.cs");
if (source.Split(hook).Length != 2 || !source.Contains("        cleanupButton.Click += OnCleanupClicked;\n" + hook) ||
    Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.Replace(hook, "")))) !=
    "C2F999ECAEF1A05EB69B0D54E4289C1D2D43FDE778A63BEC9D882209470EAAF8")
    throw new InvalidDataException("Unexpected SettingsFragment change. Use a full app build.");

using var app = ModuleDefMD.Load(args[0]);
using var android = ModuleDefMD.Load(args[1]);
var attach = android.Find("JunimoGate.Android.WebDavPanel", false).Methods.Single(m =>
    m.Name == "Attach" && m.IsStatic && m.IsPublic && m.Parameters.Count == 1);
static MethodDef OnCreated(ModuleDef module) =>
    module.Find("JunimoGate.App.SettingsFragment", false).Methods.Single(m => m.Name == "OnViewCreated");
var method = OnCreated(app);
var il = method.Body.Instructions;
if (il.Count(i => i.OpCode == OpCodes.Ret) != 1 || il[^1].OpCode != OpCodes.Ret ||
    il[^2].Operand is not IMethod last || last.Name != "add_Click" ||
    method.MethodSig.Params[0].FullName != attach.MethodSig.Params[0].FullName)
    throw new InvalidDataException("Unexpected 0.3.1 settings layout.");
var tokens = app.GetTypes().SelectMany(t => t.Methods).ToDictionary(m => m.MDToken.Raw, m => m.FullName);
il.Insert(il.Count - 1, Instruction.Create(OpCodes.Ldarg_1));
il.Insert(il.Count - 1, Instruction.Create(OpCodes.Call, new Importer(app).Import(attach)));
var options = new ModuleWriterOptions(app);
options.MetadataOptions.Flags |= MetadataFlags.PreserveAll;
app.Write(args[2], options);
using var result = ModuleDefMD.Load(args[2]);
foreach (var m in result.GetTypes().SelectMany(t => t.Methods))
    if (tokens[m.MDToken.Raw] != m.FullName)
        throw new InvalidDataException("Launcher method token changed.");
if (OnCreated(result).Body.Instructions[^2].Operand is not IMethod entry || entry.FullName != attach.FullName)
    throw new InvalidDataException("Missing WebDAV settings entry.");
Console.WriteLine($"Verified WebDAV entry and {tokens.Count} launcher method tokens.");
