using System.Security.Cryptography;

namespace Kelpie.Runtime.Credentials;

internal sealed class CredentialGuardStream(Stream inner, byte[] secret) : Stream
{
    private readonly byte[] buffer = new byte[8192 + secret.Length];
    private readonly int[] fallback = PrefixTable(secret);
    private int start, safe, end, consumed;
    private bool finished;

    private static int[] PrefixTable(byte[] pattern)
    {
        var result = new int[pattern.Length];
        for (int i = 1, j = 0; i < pattern.Length; i++)
        {
            while (j > 0 && pattern[i] != pattern[j]) j = result[j - 1];
            if (pattern[i] == pattern[j]) j++;
            result[i] = j;
        }
        return result;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken token = default)
    {
        while (start == safe && !finished && !target.IsEmpty)
        {
            int held = end - safe;
            buffer.AsSpan(safe, held).CopyTo(buffer);
            int count = await inner.ReadAsync(buffer.AsMemory(held, 8192), token);
            if ((consumed += count) > 4 * 1024 * 1024) throw new InvalidDataException("Authenticated response exceeds its raw limit.");
            start = 0; end = held + count;
            if (count == 0) { finished = true; safe = end; break; }
            int matched = held;
            for (int i = held; i < end; i++)
            {
                while (matched > 0 && buffer[i] != secret[matched]) matched = fallback[matched - 1];
                if (buffer[i] == secret[matched]) matched++;
                if (matched == secret.Length)
                {
                    finished = true; start = safe = end = 0;
                    throw new InvalidDataException("Authenticated response contained protected material.");
                }
            }
            safe = end - matched;
        }
        int length = Math.Min(safe - start, target.Length);
        buffer.AsMemory(start, length).CopyTo(target);
        start += length;
        return length;
    }

    public override Task<int> ReadAsync(byte[] value, int offset, int count, CancellationToken token) =>
        ReadAsync(value.AsMemory(offset, count), token).AsTask();
    public override int Read(byte[] value, int offset, int count) => ReadAsync(value, offset, count, default).GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] value, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) { CryptographicOperations.ZeroMemory(buffer); inner.Dispose(); }
        base.Dispose(disposing);
    }
}
