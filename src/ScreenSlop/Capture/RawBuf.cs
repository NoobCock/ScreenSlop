using System;
using System.Collections.Generic;
using System.Threading;

namespace ScreenSlop;

// Ref-counted VirtualAlloc pixel buffer with tiny bounded idle reuse (max 2 slots, nuked on idle trim).
// Replaces ArrayPool<byte>.Shared which was hoarding 350MB+ of 16MB LOH arrays in per-core TLS stacks like a memory goblin.
internal sealed unsafe class RawBuf : IDisposable
{
    private const int MaxCached = 1;
    private const int MaxPoolableBytes = 36 * 1024 * 1024;
    private static readonly object PoolLock = new();
    private static readonly List<(IntPtr Ptr, int Cap)> Pool = new(MaxCached);

    public IntPtr Handle { get; private set; }
    public byte* Ptr => (byte*) Handle;
    public int Length { get; private set; }
    private int _cap;
    private int _refs = 1;

    private RawBuf(IntPtr ptr, int cap, int len)
    {
        Handle = ptr;
        _cap = cap;
        Length = len;
    }

    public RawBuf AddRef()
    {
        int n = Interlocked.Increment(ref _refs);
        if (n <= 1)
            throw new ObjectDisposedException(nameof(RawBuf));
        return this;
    }

    public static RawBuf Rent(int minBytes)
    {
        if (minBytes <= 0) minBytes = 4096;
        // Round up to 64KB VirtualAlloc granularity
        int want = (minBytes + 65535) & ~65535;

        lock (PoolLock)
        {
            int bestIdx = -1;
            int bestCap = int.MaxValue;
            for (int i = 0; i < Pool.Count; i++)
            {
                int c = Pool[i].Cap;
                if (c >= minBytes && c <= want + (want >> 1) && c < bestCap)
                {
                    bestCap = c;
                    bestIdx = i;
                }
            }

            if (bestIdx >= 0)
            {
                var hit = Pool[bestIdx];
                Pool.RemoveAt(bestIdx);
                return new RawBuf(hit.Ptr, hit.Cap, minBytes);
            }
        }

        IntPtr mem = Win32.VirtualAlloc(IntPtr.Zero, (UIntPtr) want, Win32.MEM_COMMIT | Win32.MEM_RESERVE, Win32.PAGE_READWRITE);
        if (mem == IntPtr.Zero)
            throw new OutOfMemoryException($"VirtualAlloc({want}) failed");
        return new RawBuf(mem, want, minBytes);
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _refs) != 0) return;

        IntPtr ptr = Handle;
        int cap = _cap;
        Handle = IntPtr.Zero;
        _cap = 0;
        Length = 0;
        if (ptr == IntPtr.Zero) return;

        bool keep = false;
        if (cap <= MaxPoolableBytes)
        {
            lock (PoolLock)
            {
                if (Pool.Count < MaxCached)
                {
                    Pool.Add((ptr, cap));
                    keep = true;
                }
            }
        }

        if (!keep)
            Win32.VirtualFree(ptr, UIntPtr.Zero, Win32.MEM_RELEASE);
    }

    public static void TrimIdle()
    {
        List<(IntPtr Ptr, int Cap)>? toFree = null;
        lock (PoolLock)
        {
            if (Pool.Count == 0) return;
            toFree = new List<(IntPtr, int)>(Pool);
            Pool.Clear();
        }

        foreach (var (ptr, _) in toFree)
            if (ptr != IntPtr.Zero)
                Win32.VirtualFree(ptr, UIntPtr.Zero, Win32.MEM_RELEASE);
    }
}
