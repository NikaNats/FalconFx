using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FalconFX.MatchingEngine;

/// <summary>
///     Zero-allocation, cache-friendly open-addressed map from OrderId (long) to OrderPool
///     index (int &gt;= 0). Slots hold index + 1 so that 0 means empty: a new map needs no
///     initialisation pass and untouched pages cost no physical memory. Backward-shift deletion
///     keeps probe chains tight with zero tombstones.
/// </summary>
public sealed class PrimitiveOrderMap
{
    private readonly long[] _keys;
    private readonly int[] _values;
    private readonly int _mask;
    private int _count;

    public PrimitiveOrderMap(int maxActiveOrders)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxActiveOrders, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxActiveOrders, 1 << 29);

        // Keep load factor <= 50% for short probe chains.
        var capacity = (int)BitOperations.RoundUpToPowerOf2((uint)maxActiveOrders * 2U);
        _keys = new long[capacity];
        _values = new int[capacity];
        _mask = capacity - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Hash(long key)
    {
        // SplitMix64 finalizer: uniform distribution for sequential Snowflake IDs.
        ulong x = (ulong)key;
        x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9UL;
        x = (x ^ (x >> 27)) * 0x94d049bb133111ebUL;
        return (int)(x ^ (x >> 31));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsKey(long key) => TryGetValue(key, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(long key, out int value)
    {
        var idx = Hash(key) & _mask;
        ref var valuesRef = ref MemoryMarshal.GetArrayDataReference(_values);
        ref var keysRef = ref MemoryMarshal.GetArrayDataReference(_keys);

        while (true)
        {
            var v = Unsafe.Add(ref valuesRef, idx);
            if (v == 0)
            {
                value = -1;
                return false;
            }

            if (Unsafe.Add(ref keysRef, idx) == key)
            {
                value = v - 1;
                return true;
            }

            idx = (idx + 1) & _mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(long key, int value)
    {
        var idx = Hash(key) & _mask;
        ref var valuesRef = ref MemoryMarshal.GetArrayDataReference(_values);
        ref var keysRef = ref MemoryMarshal.GetArrayDataReference(_keys);

        while (true)
        {
            ref var v = ref Unsafe.Add(ref valuesRef, idx);
            if (v == 0)
            {
                Unsafe.Add(ref keysRef, idx) = key;
                v = value + 1;
                _count++;
                return;
            }

            if (Unsafe.Add(ref keysRef, idx) == key)
            {
                v = value + 1;
                return;
            }

            idx = (idx + 1) & _mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(long key, out int value)
    {
        var idx = Hash(key) & _mask;
        ref var valuesRef = ref MemoryMarshal.GetArrayDataReference(_values);
        ref var keysRef = ref MemoryMarshal.GetArrayDataReference(_keys);

        while (true)
        {
            var v = Unsafe.Add(ref valuesRef, idx);
            if (v == 0)
            {
                value = -1;
                return false;
            }

            if (Unsafe.Add(ref keysRef, idx) == key)
            {
                value = v - 1;
                _count--;
                ShiftBackward(idx);
                return true;
            }

            idx = (idx + 1) & _mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ShiftBackward(int hole)
    {
        ref var valuesRef = ref MemoryMarshal.GetArrayDataReference(_values);
        ref var keysRef = ref MemoryMarshal.GetArrayDataReference(_keys);

        var curr = (hole + 1) & _mask;
        while (Unsafe.Add(ref valuesRef, curr) != 0)
        {
            var key = Unsafe.Add(ref keysRef, curr);
            var natural = Hash(key) & _mask;

            if (((hole - natural) & _mask) < ((curr - natural) & _mask))
            {
                Unsafe.Add(ref keysRef, hole) = key;
                Unsafe.Add(ref valuesRef, hole) = Unsafe.Add(ref valuesRef, curr);
                hole = curr;
            }

            curr = (curr + 1) & _mask;
        }

        Unsafe.Add(ref valuesRef, hole) = 0;
    }

    public void Clear()
    {
        if (_count == 0) return;
        Array.Clear(_values);
        _count = 0;
    }
}
