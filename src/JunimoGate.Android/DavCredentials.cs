using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using System.Text.Json;

namespace JunimoGate.Android;

internal sealed record DavCredentials(string Address, string User, string Password, string Folder)
{
    private const string Alias = "JunimoGate.WebDAV.v1";

    public void Save(ISharedPreferences prefs) => SettingsSecret.Save(prefs, Alias, this);
    public static DavCredentials? Load(ISharedPreferences prefs) => SettingsSecret.Load<DavCredentials>(prefs, Alias);
}

internal static class SettingsSecret
{
    private static IKey Key(string alias)
    {
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        if (store.GetKey(alias, null) is { } key) return key;
        using var generator = KeyGenerator.GetInstance("AES", "AndroidKeyStore")!;
        using var spec = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes("GCM")!.SetEncryptionPaddings("NoPadding")!.Build();
        generator.Init(spec);
        return generator.GenerateKey()!;
    }

    public static void Save<T>(ISharedPreferences prefs, string alias, T value)
    {
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var key = Key(alias);
        cipher.Init(CipherMode.EncryptMode, key);
        var data = cipher.DoFinal(JsonSerializer.SerializeToUtf8Bytes(value))!;
        var iv = cipher.GetIV()!;
        if (iv.Length != 12) throw new InvalidDataException();
        prefs.Edit()!.PutString("connection", Convert.ToBase64String([.. iv, .. data]))!.Apply();
    }

    public static T? Load<T>(ISharedPreferences prefs, string alias) where T : class
    {
        if (prefs.GetString("connection", null) is not { } value) return null;
        var data = Convert.FromBase64String(value);
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var key = Key(alias);
        using var spec = new GCMParameterSpec(128, data[..12]);
        cipher.Init(CipherMode.DecryptMode, key, spec);
        return JsonSerializer.Deserialize<T>(cipher.DoFinal(data[12..])!);
    }
}
