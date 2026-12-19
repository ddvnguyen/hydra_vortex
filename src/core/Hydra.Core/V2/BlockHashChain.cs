using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Hydra.Core.V2;

/// <summary>
/// 128-token chained SHA-256 block hashing for the V2 metadata prefix directory.
///
/// state_0 = SHA256("hydra-v2-block|" + compat.HashSeed)
/// for each token t in block k: state = SHA256(state || int32le(t))
/// block_hash_k = first 8 bytes LE of state  (chain continues into block k+1)
///
/// The chain makes a mid-prefix edit invalidate that block and every following
/// block. A trailing partial block is also hashed so short prompts can still
/// get a prefix hit. No KV bytes are ever read or hashed here.
/// </summary>
public static class BlockHashChain
{
    public const int TokensPerBlock = 128;
    private const string Domain = "hydra-v2-block|";

    public static ulong[] Compute(
        ReadOnlySpan<int> tokens, string hashSeed,
        int blockSize = TokensPerBlock)
    {
        if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));
        var result = new ulong[(tokens.Length + blockSize - 1) / blockSize];
        if (tokens.Length == 0) return result;

        Span<byte> state = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(Domain + hashSeed), state);
        Span<byte> input = stackalloc byte[36];

        var block = 0;
        for (var start = 0; start < tokens.Length; start += blockSize, block++)
        {
            var end = Math.Min(start + blockSize, tokens.Length);
            for (var i = start; i < end; i++)
            {
                state.CopyTo(input);
                BinaryPrimitives.WriteInt32LittleEndian(input[32..], tokens[i]);
                SHA256.HashData(input, state);
            }
            result[block] = BinaryPrimitives.ReadUInt64LittleEndian(state);
        }
        return result;
    }
}
