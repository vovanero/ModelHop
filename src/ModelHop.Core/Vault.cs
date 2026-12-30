using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ModelHop.Core;

/// <summary>
/// Encrypted secret store (API keys). AES-256-GCM under a random key that Windows protects for this user (DPAPI):
/// it opens without a password, and only for this Windows user on this PC.
/// </summary>
public sealed class Vault
{
    public const string UnavailableMessage = "The key vault could not be opened. Restart ModelHop.";

    private static readonly byte[] Aad = Encoding.UTF8.GetBytes("ModelHop-vault-v1");

    private readonly string _file;
    private readonly string _rememberFile; // left by versions that had a master password
    private readonly object _gate = new();
    private byte[]? _key;
    private string? _protectedKey;
    private Dictionary<string, string> _secrets = new(StringComparer.OrdinalIgnoreCase);

    public Vault(PortablePaths paths)
    {
        _file = paths.VaultFile;
        _rememberFile = paths.VaultRememberFile;
    }

    public event EventHandler? StateChanged;

    /// <summary>False only when the vault could not be opened or created, for example because its file cannot be written.</summary>
    public bool IsOpen { get { lock (_gate) return _key is not null; } }

    /// <summary>
    /// Opens the vault, creating it on first use; nothing is ever asked. A vault from a version that had a master
    /// password is converted when this PC remembered the password. A vault that cannot be opened here (password not
    /// remembered, or made by another Windows user or PC) is kept beside the new one and an empty vault takes its place.
    /// </summary>
    /// <returns>The kept copy when an unreadable vault was replaced, otherwise null.</returns>
    public string? Open()
    {
        string? kept = null;
        lock (_gate)
        {
            if (_key is not null) return null;
            var f = ReadFile();
            var blob = f is null ? null : f.MachineKey ?? ReadRemembered();
            var key = Unprotect(blob);
            var secrets = key is null ? null : Decrypt(f!, key);
            if (secrets is null && File.Exists(_file)) kept = SetAside();
            if (secrets is null || f!.MachineKey is null)
            {
                // First use, an unreadable vault, or one still keyed by the old password: continue under a fresh key.
                secrets ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                key = RandomNumberGenerator.GetBytes(32);
                blob = Convert.ToBase64String(Dpapi.Protect(key));
                Write(key, blob, secrets);
                try { File.Delete(_rememberFile); } catch { /* unused from now on */ }
            }
            (_key, _protectedKey, _secrets) = (key, blob, secrets);
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
        return kept;
    }

    /// <summary>Drops the key and the secrets from memory; <see cref="Open"/> reads them again.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_key is not null) CryptographicOperations.ZeroMemory(_key);
            _key = null;
            _secrets.Clear();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public string? Get(string name)
    {
        lock (_gate) return _key is null ? null : _secrets.GetValueOrDefault(name);
    }

    public void Set(string name, string? value)
    {
        lock (_gate)
        {
            EnsureOpen();
            if (string.IsNullOrEmpty(value)) _secrets.Remove(name);
            else _secrets[name] = value;
            Write(_key!, _protectedKey!, _secrets);
        }
    }

    public void Rename(string oldName, string newName)
    {
        lock (_gate)
        {
            EnsureOpen();
            if (!_secrets.Remove(oldName, out var v)) return;
            _secrets[newName] = v;
            Write(_key!, _protectedKey!, _secrets);
        }
    }

    /// <summary>Moves a vault that cannot be opened out of the way, with the remembered key that might open it one day.</summary>
    private string SetAside()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var suffix = $".{stamp}.bak";
        for (var n = 2; File.Exists(_file + suffix); n++) suffix = $".{stamp}-{n}.bak"; // never over an earlier copy
        File.Move(_file, _file + suffix);
        try { if (File.Exists(_rememberFile)) File.Move(_rememberFile, _rememberFile + suffix); } catch { /* the vault copy is what matters */ }
        return _file + suffix;
    }

    private string? ReadRemembered()
    {
        try { return File.Exists(_rememberFile) ? File.ReadAllText(_rememberFile).Trim() : null; }
        catch { return null; }
    }

    private static byte[]? Unprotect(string? blob)
    {
        if (blob is null) return null;
        try { return Dpapi.TryUnprotect(Convert.FromBase64String(blob)); }
        catch (FormatException) { return null; }
    }

    /// <summary>The secrets in the file, or null when the key does not open it.</summary>
    private static Dictionary<string, string>? Decrypt(VaultFileModel f, byte[] key)
    {
        var secrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (f.Data is null || f.Nonce is null || f.Tag is null) return secrets;
        try
        {
            var cipher = Convert.FromBase64String(f.Data);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(Convert.FromBase64String(f.Nonce), cipher, Convert.FromBase64String(f.Tag), plain, Aad);
            foreach (var kv in JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new()) secrets[kv.Key] = kv.Value;
            CryptographicOperations.ZeroMemory(plain);
            return secrets;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private void Write(byte[] key, string protectedKey, Dictionary<string, string> secrets)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(secrets);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, plain, cipher, tag, Aad);
        CryptographicOperations.ZeroMemory(plain);
        JsonUtil.WriteFile(_file, new VaultFileModel
        {
            MachineKey = protectedKey,
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Data = Convert.ToBase64String(cipher),
        });
    }

    private VaultFileModel? ReadFile()
    {
        try { return JsonUtil.ReadFile<VaultFileModel>(_file); }
        catch { return null; }
    }

    private void EnsureOpen()
    {
        if (_key is null) throw new InvalidOperationException(UnavailableMessage);
    }

    private sealed class VaultFileModel
    {
        public int Version { get; set; } = 1;
        public string? MachineKey { get; set; }
        public string? Nonce { get; set; }
        public string? Tag { get; set; }
        public string? Data { get; set; }
    }
}
