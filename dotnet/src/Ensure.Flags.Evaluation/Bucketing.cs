using System.Text;

namespace Ensure.Flags.Evaluation;

/// <summary>
/// Deterministic bucketing shared with the TypeScript evaluator:
/// bucket = murmur3_x86_32(utf8("{salt}.{value}"), seed 0) mod 100000.
/// </summary>
public static class Bucketing
{
    public const int BucketCount = 100_000;

    public static int Bucket(string salt, string value) =>
        (int)(Murmur3(Encoding.UTF8.GetBytes($"{salt}.{value}")) % BucketCount);

    public static uint Murmur3(ReadOnlySpan<byte> data, uint seed = 0)
    {
        const uint c1 = 0xcc9e2d51, c2 = 0x1b873593;
        uint h = seed;
        int blocks = data.Length / 4;
        for (int i = 0; i < blocks; i++)
        {
            uint k = (uint)(data[i * 4] | data[i * 4 + 1] << 8 | data[i * 4 + 2] << 16 | data[i * 4 + 3] << 24);
            k *= c1; k = Rotl(k, 15); k *= c2;
            h ^= k; h = Rotl(h, 13); h = h * 5 + 0xe6546b64;
        }
        uint k1 = 0;
        int tail = blocks * 4;
        switch (data.Length & 3)
        {
            case 3: k1 ^= (uint)data[tail + 2] << 16; goto case 2;
            case 2: k1 ^= (uint)data[tail + 1] << 8; goto case 1;
            case 1:
                k1 ^= data[tail];
                k1 *= c1; k1 = Rotl(k1, 15); k1 *= c2; h ^= k1;
                break;
        }
        h ^= (uint)data.Length;
        h ^= h >> 16; h *= 0x85ebca6b;
        h ^= h >> 13; h *= 0xc2b2ae35;
        h ^= h >> 16;
        return h;
    }

    private static uint Rotl(uint x, int r) => (x << r) | (x >> (32 - r));
}
