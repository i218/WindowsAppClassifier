using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WindowsAppClassifier;

internal enum DiagnosticCode { ScanUnavailable, ScanRestored }

/// <summary>Writes optional local diagnostic events encrypted for the configured recipient.</summary>
public sealed class EncryptedDiagnostics
{
    private const int MaximumRecords = 128;
    private const string PublicKeyLabel = "PUBLIC KEY";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<DiagnosticCode>() }
    };

    private readonly string _directory;
    private readonly byte[] _publicKey;
    private readonly string _keyId;
    private int _attempts;

    /// <summary>Creates a diagnostic writer that requires only the recipient's public key.</summary>
    /// <param name="localDirectory">An existing dedicated folder on a fixed local drive.</param>
    /// <param name="rsaPublicKeyPem">One RSA SPKI public key encoded as PEM, with at least 2048 bits.</param>
    public EncryptedDiagnostics(string localDirectory, string rsaPublicKeyPem)
    {
        ArgumentNullException.ThrowIfNull(localDirectory);
        ArgumentNullException.ThrowIfNull(rsaPublicKeyPem);

        var pem = rsaPublicKeyPem.AsSpan().Trim();
        if (!PemEncoding.TryFind(pem, out var fields)
            || !pem[fields.Label].SequenceEqual(PublicKeyLabel)
            || pem[fields.Location].Length != pem.Length)
        {
            throw new ArgumentException("Expected exactly one RSA PUBLIC KEY (SPKI) PEM.", nameof(rsaPublicKeyPem));
        }

        _publicKey = Convert.FromBase64String(pem[fields.Base64Data].ToString());
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(_publicKey, out var read);
        if (read != _publicKey.Length || rsa.KeySize < 2048)
        {
            throw new ArgumentException("Expected an RSA public key of at least 2048 bits.", nameof(rsaPublicKeyPem));
        }

        _keyId = Convert.ToHexString(SHA256.HashData(_publicKey));
        _directory = LocalFiles.Validate(localDirectory, directory: true);
        var root = Path.GetPathRoot(_directory);
        if (string.Equals(_directory, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A dedicated diagnostics folder is required.", nameof(localDirectory));
        }
    }

    internal bool TryWrite(DiagnosticCode code)
    {
        if (Interlocked.Increment(ref _attempts) > MaximumRecords)
        {
            return false;
        }

        // The serializer only accepts a fixed code and UTC timestamp.
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new DiagnosticEntry(DateTimeOffset.UtcNow, code), JsonOptions);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(_publicKey, out _);
            var wrappedKey = rsa.Encrypt(key, RSAEncryptionPadding.OaepSHA256);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];

            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, "WindowsAppClassifier.Diagnostics.v1"u8);

            var envelope = new Envelope(1, _keyId, wrappedKey, nonce, tag, ciphertext);
            var directory = LocalFiles.Validate(_directory, directory: true);
            var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".encrypted.jsonl");
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, envelope, JsonOptions);
            file.WriteByte((byte)'\n');
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private sealed record DiagnosticEntry(DateTimeOffset AtUtc, DiagnosticCode Code);
    private sealed record Envelope(int Version, string KeyId, byte[] WrappedKey, byte[] Nonce, byte[] Tag, byte[] Ciphertext);
}
