using System.Security.Cryptography;
using System.Text.Json;

namespace Kelpie.Runtime;

internal sealed class SealedCheckpoint
{
    private static ReadOnlySpan<byte> Header => "KELPIE02"u8;
    private readonly byte[] key;
    private const int Prefix = 8 + 12 + 16;

    internal SealedCheckpoint(byte[] secret)
    {
        if (secret.Length != 32) throw new ArgumentException("Expected a 32-byte checkpoint key.");
        key = secret.ToArray();
    }

    internal byte[] Encode(Checkpoint data)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(data);
        try
        {
            var output = new byte[checked(Prefix + clear.Length)];
            Header.CopyTo(output);
            var nonce = output.AsSpan(8, 12);
            RandomNumberGenerator.Fill(nonce);
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(nonce, clear, output.AsSpan(Prefix), output.AsSpan(20, 16), data.Id.ToByteArray());
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    internal Checkpoint Decode(Guid id, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Prefix || !bytes.StartsWith(Header))
            throw new InvalidDataException("Unknown checkpoint envelope.");
        byte[] clear = new byte[bytes.Length - Prefix];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(bytes.Slice(8, 12), bytes[Prefix..], bytes.Slice(20, 16), clear, id.ToByteArray());
            return JsonSerializer.Deserialize<Checkpoint>(clear) ?? throw new InvalidDataException();
        }
        catch (CryptographicException e) { throw new InvalidDataException("Checkpoint authentication failed.", e); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
