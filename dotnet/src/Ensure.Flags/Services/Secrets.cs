using System.Security.Cryptography;
using System.Text;

namespace Ensure.Flags.Services;

/// <summary>Generates and hashes SDK keys and access tokens. Only hashes are stored (client keys excepted, which are public).</summary>
public static class Secrets
{
    public const string ServerKeyPrefix = "srv-";
    public const string ClientKeyPrefix = "cli-";
    public const string AccessTokenPrefix = "ens_";

    public static string NewKey(string prefix)
    {
        Span<byte> bytes = stackalloc byte[24];
        RandomNumberGenerator.Fill(bytes);
        return prefix + Convert.ToBase64String(bytes).Replace('+', 'A').Replace('/', 'B').TrimEnd('=');
    }

    public static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public static string DisplayPrefix(string value) => value.Length <= 10 ? value : value[..10];
}
