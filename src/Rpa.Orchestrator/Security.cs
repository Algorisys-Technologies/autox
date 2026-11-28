using System.Security.Cryptography;
using System.Text;

namespace Rpa.Orchestrator;

public static class Tokens
{
    /// <summary>Random URL-safe token (256 bits).</summary>
    public static string New(string prefix) =>
        prefix + "_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Tokens are stored hashed: a leaked database does not leak working tokens.</summary>
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

/// <summary>
/// AES-256-GCM for the credential vault. The key comes from RPA_ORCH_KEY (base64, 32 bytes) or from
/// &lt;data&gt;/master.key, created on first start (owner-only permissions where supported).
/// Stored format: nonce (12) | tag (16) | ciphertext.
/// </summary>
public sealed class Vault
{
    private readonly byte[] _key;

    public Vault(byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("The vault key must be 32 bytes.");
        _key = key;
    }

    public static Vault Open(string dataDir)
    {
        var env = Environment.GetEnvironmentVariable("RPA_ORCH_KEY");
        if (!string.IsNullOrEmpty(env)) return new Vault(Convert.FromBase64String(env));
        var path = Path.Combine(dataDir, "master.key");
        if (!File.Exists(path))
        {
            // Created owner-only from the start (no window with default permissions).
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var f = new FileStream(path, options)) f.Write(RandomNumberGenerator.GetBytes(32));
        }
        return new Vault(File.ReadAllBytes(path));
    }

    public byte[] Encrypt(string plaintext, string name)
    {
        var data = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[data.Length];
        using var gcm = new AesGcm(_key, 16);
        gcm.Encrypt(nonce, data, cipher, tag, Encoding.UTF8.GetBytes(name));   // name as associated data: no swapping blobs
        return [.. nonce, .. tag, .. cipher];
    }

    public string Decrypt(byte[] blob, string name)
    {
        var plain = new byte[blob.Length - 28];
        using var gcm = new AesGcm(_key, 16);
        gcm.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(name));
        return Encoding.UTF8.GetString(plain);
    }
}
