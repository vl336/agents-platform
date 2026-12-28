using System.Security.Cryptography;
using System.Text;
using ControlPlane.RunnerChannel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Services;

public interface ISessionStateProtector
{
    string Encrypt(string plaintext);
    string Decrypt(string ciphertext);
}

/// <summary>
/// Encrypts and decrypts reusable harness session bundles stored in
/// <c>HarnessAccountProfiles.SessionStateEncrypted</c> using AES-256-GCM with an HKDF-derived key.
/// </summary>
public sealed class AesGcmSessionStateProtector : ISessionStateProtector
{
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const string Prefix = "v1:";
    private static readonly byte[] HkdfSalt = "agents-platform-session-salt-v1"u8.ToArray();
    private static readonly byte[] HkdfInfo = "agents-platform-harness-session-aes256gcm"u8.ToArray();

    private readonly byte[] _key;

    public AesGcmSessionStateProtector(
        IConfiguration configuration,
        IOptions<RunnerAuthOptions> runnerAuthOptions,
        ILogger<AesGcmSessionStateProtector> logger,
        IHostEnvironment? environment = null)
    {
        var rawKey = configuration["SESSION_ENCRYPTION_KEY"]
            ?? configuration["SessionProtection:EncryptionKey"]
            ?? runnerAuthOptions.Value.SigningKey
            ?? Environment.GetEnvironmentVariable("SESSION_ENCRYPTION_KEY")
            ?? Environment.GetEnvironmentVariable("RUNNER_TOKEN_SIGNING_KEY");

        if (string.IsNullOrWhiteSpace(rawKey))
        {
            if (environment is not null && !environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    "SESSION_ENCRYPTION_KEY (or RUNNER_TOKEN_SIGNING_KEY) must be configured in non-Development environments.");
            }

            _key = RandomNumberGenerator.GetBytes(32);
            logger.LogWarning("SESSION_ENCRYPTION_KEY is not configured; using an ephemeral random key (Development only).");
        }
        else
        {
            var ikm = Encoding.UTF8.GetBytes(rawKey);
            if (ikm.Length < 32)
            {
                throw new InvalidOperationException("Session encryption key material must be at least 32 UTF-8 bytes.");
            }

            _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, HkdfSalt, HkdfInfo);
        }
    }

    public string Encrypt(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[TagSizeBytes];

        using var aes = new AesGcm(_key, TagSizeBytes);
        aes.Encrypt(nonce, plaintextBytes, ciphertext, tag);

        var combined = new byte[NonceSizeBytes + TagSizeBytes + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSizeBytes);
        Buffer.BlockCopy(tag, 0, combined, NonceSizeBytes, TagSizeBytes);
        Buffer.BlockCopy(ciphertext, 0, combined, NonceSizeBytes + TagSizeBytes, ciphertext.Length);

        return Prefix + Convert.ToBase64String(combined);
    }

    public string Decrypt(string ciphertext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ciphertext);

        if (!ciphertext.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new CryptographicException("Unsupported session ciphertext format.");
        }

        var combined = Convert.FromBase64String(ciphertext[Prefix.Length..]);
        if (combined.Length < NonceSizeBytes + TagSizeBytes)
        {
            throw new CryptographicException("Session ciphertext payload is truncated.");
        }

        var nonce = combined.AsSpan(0, NonceSizeBytes);
        var tag = combined.AsSpan(NonceSizeBytes, TagSizeBytes);
        var encrypted = combined.AsSpan(NonceSizeBytes + TagSizeBytes);
        var plaintext = new byte[encrypted.Length];

        using var aes = new AesGcm(_key, TagSizeBytes);
        aes.Decrypt(nonce, encrypted, tag, plaintext);

        return Encoding.UTF8.GetString(plaintext);
    }
}
