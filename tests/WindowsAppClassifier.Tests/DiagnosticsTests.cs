using System.Security.Cryptography;
using System.Text.Json;
using WindowsAppClassifier.Api;

namespace WindowsAppClassifier.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public void ApiDiagnosticsCanBeDisabledWithoutReadingStoredOptions()
    {
        Assert.Null(ApiSettings.LoadDiagnostics(name => name == "WAC_DIAGNOSTICS_ENABLED"
            ? "0" : throw new InvalidOperationException("Diagnostics options should not be read.")));
        Assert.Null(ApiSettings.LoadDiagnostics(_ => null));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("unexpected")]
    public void ApiDiagnosticsRejectIncompleteOrInvalidConfiguration(string enabled)
    {
        Assert.Throws<ArgumentException>(() => ApiSettings.LoadDiagnostics(
            name => name == "WAC_DIAGNOSTICS_ENABLED" ? enabled : null));
    }

    [Theory]
    [InlineData("1")]
    [InlineData(null)]
    public void ApiDiagnosticsUseTheConfiguredRecipient(string? enabled)
    {
        var directory = Directory.CreateTempSubdirectory("WacTests-");
        try
        {
            using var recipient = RSA.Create(2048);
            var publicKey = recipient.ExportSubjectPublicKeyInfoPem();
            var diagnostic = Assert.IsType<EncryptedDiagnostics>(ApiSettings.LoadDiagnostics(name => name switch
            {
                "WAC_DIAGNOSTICS_ENABLED" => enabled,
                "WAC_DIAGNOSTICS_DIR" => directory.FullName,
                "WAC_DIAGNOSTICS_PUBLIC_KEY_PEM" => publicKey,
                _ => null
            }));
            Assert.True(diagnostic.TryWrite(DiagnosticCode.ScanUnavailable));
            using var envelope = JsonDocument.Parse(File.ReadAllText(Assert.Single(directory.GetFiles()).FullName));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(recipient.ExportSubjectPublicKeyInfo())),
                envelope.RootElement.GetProperty("keyId").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void EnvelopeRequiresTheRecipientKeyAndRejectsTampering()
    {
        var directory = Directory.CreateTempSubdirectory("WacTests-");
        try
        {
            using var recipient = RSA.Create(2048);
            using var wrongRecipient = RSA.Create(2048);
            Assert.Throws<ArgumentException>(() =>
                new EncryptedDiagnostics(directory.FullName, recipient.ExportPkcs8PrivateKeyPem()));
            var diagnostics = new EncryptedDiagnostics(directory.FullName, recipient.ExportSubjectPublicKeyInfoPem());
            Assert.Empty(directory.GetFiles());
            Assert.True(diagnostics.TryWrite(DiagnosticCode.ScanUnavailable));

            var envelope = File.ReadAllText(Assert.Single(directory.GetFiles()).FullName);
            Assert.DoesNotContain("ScanUnavailable", envelope);
            Assert.DoesNotContain("atUtc", envelope);
            using var document = JsonDocument.Parse(envelope);
            var root = document.RootElement;
            Assert.Equal(1, root.GetProperty("version").GetInt32());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(recipient.ExportSubjectPublicKeyInfo())),
                root.GetProperty("keyId").GetString());

            var wrappedKey = root.GetProperty("wrappedKey").GetBytesFromBase64();
            Assert.ThrowsAny<CryptographicException>(() => wrongRecipient.Decrypt(wrappedKey, RSAEncryptionPadding.OaepSHA256));
            var key = recipient.Decrypt(wrappedKey, RSAEncryptionPadding.OaepSHA256);
            var nonce = root.GetProperty("nonce").GetBytesFromBase64();
            var tag = root.GetProperty("tag").GetBytesFromBase64();
            var ciphertext = root.GetProperty("ciphertext").GetBytesFromBase64();
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, "WindowsAppClassifier.Diagnostics.v1"u8);
            using var entry = JsonDocument.Parse(plaintext);
            Assert.Equal("ScanUnavailable", entry.RootElement.GetProperty("code").GetString());
            Assert.True(entry.RootElement.GetProperty("atUtc").TryGetDateTimeOffset(out _));
            ciphertext[0] ^= 1;
            Assert.Throws<AuthenticationTagMismatchException>(() =>
                aes.Decrypt(nonce, ciphertext, tag, plaintext, "WindowsAppClassifier.Diagnostics.v1"u8));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ARemovedDiagnosticsFolderProducesNoFallbackFile()
    {
        var directory = Directory.CreateTempSubdirectory("WacTests-");
        using var rsa = RSA.Create(2048);
        var diagnostics = new EncryptedDiagnostics(directory.FullName, rsa.ExportSubjectPublicKeyInfoPem());
        directory.Delete();
        Assert.False(diagnostics.TryWrite(DiagnosticCode.ScanUnavailable));
        Assert.False(Directory.Exists(directory.FullName));
    }
}
